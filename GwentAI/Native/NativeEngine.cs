using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace System.Runtime.InteropServices
{
    // .NET 5's attribute, which the client's mscorlib (net35) lacks. CoreCLR
    // recognizes it by its full name on a P/Invoke; Mono 6.14 looks it up in
    // its own corlib only, so there it changes nothing.
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class SuppressGCTransitionAttribute : Attribute
    {
    }
}

namespace GwentAI.Native
{
    // The native rules engine (the Rust cdylib of branch `engine`,
    // engine/include/gwent_engine.h, ABI 2) behind GWENT_NATIVE=1, default
    // off: the search design Off, nothing here
    // runs and the library is never loaded.
    //
    // The structs below are the header's, field for field. Only integers and
    // pointers cross; every call that fails throws NativeEngineException with
    // the engine's own message.
    public static class NativeEngine
    {
        public const string Variable = "GWENT_NATIVE";
        public const string LibraryVariable = "GWENT_NATIVE_LIB";
        public const uint AbiVersion = NativeSearchAbi.Version;
        public static readonly bool On = Environment.GetEnvironmentVariable(Variable) == "1";
        // GWENT_NATIVE_PLAYOUT=1: the search's play-out runs in the engine
        // (stage A, the search design); "check":
        // both, and the run fails on the first difference. Only with GWENT_NATIVE=1.
        public const string PlayoutVariable = "GWENT_NATIVE_PLAYOUT";
        public static readonly string PlayoutMode = On ? Environment.GetEnvironmentVariable(PlayoutVariable) : null;
        public static readonly bool PlayoutOn = PlayoutMode == "1" || PlayoutMode == "check";
        public static readonly bool PlayoutCheck = PlayoutMode == "check";
        // GWENT_NATIVE_SEARCH=1: the search's tree runs in the engine (stage C, ABI 4,
        // the search design); "check": both, and the run fails
        // on the first difference. Only with GWENT_NATIVE=1.
        public const string SearchVariable = "GWENT_NATIVE_SEARCH";
        public static readonly string SearchMode = On ? Environment.GetEnvironmentVariable(SearchVariable) : null;
        public static readonly bool SearchOn = SearchMode == "1" || SearchMode == "check";
        public static readonly bool SearchCheck = SearchMode == "check";

        private const string Lib = "gwent_engine";
        private static readonly bool MacOS = Directory.Exists("/System/Library/CoreServices");
        // The workers' .NET host on Windows (GwentHost.Core). The game itself, under Wine or native,
        // never loads the engine: GWENT_NATIVE is set for the workers only.
        private static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        private static readonly string LibFile = NativeLibraryName.For(Windows, MacOS);

        // --- Loading -------------------------------------------------------

        private static readonly object s_LoadLock = new object();
        private static bool s_Loaded;

        // The library: GWENT_NATIVE_LIB, or native/libgwent_engine.so (.dylib on macOS,
        // gwent_engine.dll on Windows) beside this assembly (dist/host/native/ for the
        // headless host). It is opened by path first; the DllImports below then resolve to its
        // platform library name. A library found elsewhere under that name is refused.
        public static void Load()
        {
            lock (s_LoadLock)
            {
                if (s_Loaded)
                {
                    return;
                }
                string path = Environment.GetEnvironmentVariable(LibraryVariable);
                if (string.IsNullOrEmpty(path))
                {
                    path = Path.Combine(Path.Combine(Path.GetDirectoryName(typeof(NativeEngine).Assembly.Location), "native"), LibFile);
                }
                if (!File.Exists(path))
                {
                    throw new NativeEngineException($"{Variable}=1 needs the native engine at {path} (or {LibraryVariable})");
                }
                IntPtr handle = Dl.Open(path);
                if (handle == IntPtr.Zero)
                {
                    throw new NativeEngineException($"{Dl.OpenCall} {path}: {Dl.Error()}");
                }
                IntPtr byName = Dl.Loaded(LibFile);
                if (byName != handle)
                {
                    throw new NativeEngineException($"{path} does not answer to the name {LibFile} ({(Windows ? "its file name" : "its soname")}): the P/Invokes would load another library");
                }
                uint abi = gw_abi_version();
                if (!NativeSearchAbi.Accepts(abi))
                {
                    throw new NativeEngineException($"{path} speaks ABI {abi}; this build speaks {AbiVersion}");
                }
                s_Loaded = true;
            }
        }

        private static class Dl
        {
            public const int RtldNow = 2;
            public static readonly int RtldNoLoad = MacOS ? 0x10 : 4;
            public static readonly int RtldGlobal = MacOS ? 0x8 : 0x100;
            public static readonly string OpenCall = Windows ? "LoadLibraryEx" : "dlopen";
            // LoadLibraryExW's search: the DLL's own folder, then the system folders and the folders added
            // for the process, and not PATH. The flags equal Python's ctypes.CDLL (3.8 and later) in
            // scripts/local_session.py library_abi, but the processes differ: python.exe holds
            // vcruntime140.dll in its folder, dotnet.exe may not. That is why the DLL is built with a
            // static C runtime (the optional engine build), so that the check there and the load here agree.
            private const uint WinSearchDllLoadDir = 0x100;
            private const uint WinSearchDefaultDirs = 0x1000;
            // SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX: while the loader opens the library, the thread
            // shows no message box for a file or dependency it cannot open (a headless worker would wait on
            // it); the load fails with its Win32 error instead. A raw LoadLibraryExW does not set this.
            private const uint WinNoErrorDialogs = 0x0001 | 0x8000;
            // The Win32 error of this thread's last WinOpen. Open reads it before the error mode is restored
            // (that P/Invoke also sets the last error), and Error() reports it.
            [ThreadStatic]
            private static int t_WinOpenError;

            // The library at this path, its symbols global. Zero when it does not load.
            public static IntPtr Open(string path)
            {
                if (!Windows)
                {
                    return dlopen(path, RtldNow | RtldGlobal);
                }
                uint previousMode;
                bool modeSet = WinSetErrorMode(WinNoErrorDialogs, out previousMode);
                try
                {
                    IntPtr handle = WinOpen(Path.GetFullPath(path), IntPtr.Zero, WinSearchDefaultDirs | WinSearchDllLoadDir);
                    t_WinOpenError = Marshal.GetLastWin32Error();
                    return handle;
                }
                finally
                {
                    if (modeSet)
                    {
                        uint ignored;
                        WinSetErrorMode(previousMode, out ignored);
                    }
                }
            }

            // The handle of the library already loaded under this file name; zero when none is. The
            // P/Invokes resolve their name to the library the loader holds under it.
            public static IntPtr Loaded(string name)
            {
                return Windows ? WinLoaded(name) : dlopen(name, RtldNow | RtldNoLoad);
            }

            private static IntPtr dlopen(string file, int mode)
            {
                return MacOS ? MacOpen(file, mode) : LinuxOpen(file, mode);
            }

            [DllImport("libdl.so.2", EntryPoint = "dlopen")]
            private static extern IntPtr LinuxOpen(string file, int mode);

            [DllImport("libdl.so.2", EntryPoint = "dlerror")]
            private static extern IntPtr LinuxError();

            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen")]
            private static extern IntPtr MacOpen(string file, int mode);

            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlerror")]
            private static extern IntPtr MacError();

            [DllImport("kernel32", EntryPoint = "LoadLibraryExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr WinOpen(string file, IntPtr reserved, uint flags);

            [DllImport("kernel32", EntryPoint = "GetModuleHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
            private static extern IntPtr WinLoaded(string module);

            [DllImport("kernel32", EntryPoint = "SetThreadErrorMode", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool WinSetErrorMode(uint newMode, out uint oldMode);

            public static string Error()
            {
                if (Windows)
                {
                    // 126: the DLL or one it needs is not found (the Visual C++ runtime, for one built
                    // without +crt-static); 193: the DLL's bitness is not the process's.
                    int code = t_WinOpenError;
                    return "Win32 error " + code + ": " + new System.ComponentModel.Win32Exception(code).Message;
                }
                IntPtr text = MacOS ? MacError() : LinuxError();
                return text == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(text);
            }
        }

        // --- The engine of this thread --------------------------------------

        // One engine per thread (a GwEng is single-threaded); the client data
        // is shared by every engine of the process.
        [ThreadStatic]
        private static IntPtr t_Eng;

        public static IntPtr Eng
        {
            get
            {
                if (t_Eng == IntPtr.Zero)
                {
                    Load();
                    string defs = Environment.GetEnvironmentVariable("GWENT_CLIENTDEFS");
                    t_Eng = gw_eng_new(string.IsNullOrEmpty(defs) ? null : defs);
                    if (t_Eng == IntPtr.Zero)
                    {
                        throw new NativeEngineException("gw_eng_new: " + LastError(IntPtr.Zero));
                    }
                    if (PlayoutOn || SearchOn)
                    {
                        Search.PlayoutTables.Send(t_Eng);
                    }
                }
                return t_Eng;
            }
        }

        public static unsafe string LastError(IntPtr eng)
        {
            byte[] buffer = new byte[4096];
            int length;
            fixed (byte* text = buffer)
            {
                length = gw_last_error(eng, text, buffer.Length);
            }
            return Encoding.UTF8.GetString(buffer, 0, Math.Max(0, Math.Min(length, buffer.Length - 1)));
        }

        // Throws on an error status; returns the status (a count) otherwise.
        // Check with the call timed into its seam phase (GWENT_PHASE_CLOCK):
        // the start is taken before the call, since C# evaluates arguments
        // left to right.
        public static int Check(long start, int status, string call)
        {
            Search.PhaseClock.Stop(SeamPhase(call), start);
            return Check(status, call);
        }

        private static Search.Phase SeamPhase(string call)
        {
            switch (call)
            {
                case "st_clone": return Search.Phase.SeamClone;
                case "st_determinize": return Search.Phase.SeamDeterminize;
                case "st_run": return Search.Phase.SeamRun;
                case "st_requests": return Search.Phase.SeamRequests;
                case "st_legal": return Search.Phase.SeamLegal;
                case "st_apply":
                case "st_apply_move": return Search.Phase.SeamApply;
                case "st_playable": return Search.Phase.SeamPlayable;
                case "st_positions": return Search.Phase.SeamPositions;
                case "st_request_info": return Search.Phase.SeamRequestInfo;
                case "st_zone": return Search.Phase.SeamZone;
                case "st_result": return Search.Phase.SeamResult;
                case "st_encode": return Search.Phase.SeamEncode;
                case "st_playout": return Search.Phase.SeamPlayout;
                case "st_search": return Search.Phase.SeamSearch;
                default: return Search.Phase.SeamView;
            }
        }

        public static int Check(int status, string call)
        {
            if (status < 0)
            {
                throw new NativeEngineException($"{call}: {StatusName(status)}: {LastError(t_Eng)}");
            }
            return status;
        }

        private static string StatusName(int status)
        {
            switch (status)
            {
                case -1: return "panic";
                case -2: return "bad argument";
                case -3: return "wrong state";
                case -5: return "rules error";
                case -6: return "dead state";
                case -7: return "data error";
                default: return "status " + status;
            }
        }

        // --- Keys -----------------------------------------------------------

        // The text of every key by its interned id, and the id of every text
        // seen, so a tree key is the same string the managed Actions.Legal
        // builds and tree dictionaries stay byte-identical.
        private static string[] s_Keys = new string[1024];
        private static readonly Dictionary<string, uint> s_Ids = new Dictionary<string, uint>(StringComparer.Ordinal);
        private static readonly object s_KeyLock = new object();

        public static unsafe string KeyText(uint key)
        {
            string[] keys = s_Keys;
            if (key < keys.Length && keys[key] != null)
            {
                return keys[key];
            }
            lock (s_KeyLock)
            {
                if (key >= s_Keys.Length)
                {
                    string[] grown = new string[Math.Max(s_Keys.Length * 2, (int)key + 1)];
                    Array.Copy(s_Keys, grown, s_Keys.Length);
                    s_Keys = grown;
                }
                if (s_Keys[key] == null)
                {
                    byte[] buffer = new byte[256];
                    int length;
                    fixed (byte* text = buffer)
                    {
                        length = Check(gw_key_text(key, text, buffer.Length), "gw_key_text");
                    }
                    if (length > buffer.Length)
                    {
                        buffer = new byte[length];
                        fixed (byte* text = buffer)
                        {
                            Check(gw_key_text(key, text, buffer.Length), "gw_key_text");
                        }
                    }
                    string value = Encoding.UTF8.GetString(buffer, 0, length);
                    s_Keys[key] = value;
                    s_Ids[value] = key;
                }
                return s_Keys[key];
            }
        }

        public static unsafe uint KeyId(string text)
        {
            lock (s_KeyLock)
            {
                if (s_Ids.TryGetValue(text, out uint id))
                {
                    return id;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                {
                    id = gw_key_intern(data, bytes.Length);
                }
                s_Ids[text] = id;
                return id;
            }
        }

        // --- The C ABI (gwent_engine.h) -------------------------------------

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint gw_abi_version();

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr gw_eng_new([MarshalAs(UnmanagedType.LPStr)] string clientdefsDir);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gw_eng_free(IntPtr eng);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe int gw_last_error(IntPtr eng, byte* buf, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        private static extern unsafe int gw_key_text(uint key, byte* buf, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        private static extern unsafe uint gw_key_intern(byte* text, int len);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern int gw_key_count();

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int st_new(IntPtr eng, [MarshalAs(UnmanagedType.LPStr)] string settingsJson, int seed, uint* st);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int st_free(IntPtr eng, uint st);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_clone(IntPtr eng, uint src, uint* dst);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_determinize(IntPtr eng, uint st, GwDeterminize* d);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_run(IntPtr eng, uint st, int maxSteps, GwEv* ev);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_requests(IntPtr eng, uint st, GwRequest* output, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_legal(IntPtr eng, uint st, int requestId, uint* taken, int nTaken, int groupPlays, int observer,
                                                 int neighbourSlots, uint* outKeys, GwOption* outOptions, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern int st_apply(IntPtr eng, uint st, int requestId, int legalIndex);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_view(IntPtr eng, uint st, int seat, GwView* view, GwCard* cards, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_encode(IntPtr eng, uint st, int seat, int flags, ushort* rememberedIds, int* rememberedTemplates,
                                                  int nRemembered, int* globals, int* cards, int capCards);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_result(IntPtr eng, uint st, GwResult* output);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int tpl_table(IntPtr eng, GwTemplate* output, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int st_trace(IntPtr eng, uint st, [MarshalAs(UnmanagedType.LPStr)] string dir, [MarshalAs(UnmanagedType.LPStr)] string id,
                                          int flags);

        // --- ABI 2 calls (memo section 2, G1 to G4) ---------------------------

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_playable(IntPtr eng, uint st, int requestId, ushort* outIds, int cap, int* canPass);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_positions(IntPtr eng, uint st, int seat, int cardId, GwPos* output, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern int st_apply_move(IntPtr eng, uint st, int requestId, int moveKind, int cardId, int posPlayer, int location, int index);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_request_info(IntPtr eng, uint st, int requestId, int seat, GwRequestInfo* info, GwChoiceCard* choices, int cap);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition, SuppressUnmanagedCodeSecurity]
        public static extern unsafe int st_zone(IntPtr eng, uint st, int player, int location, ushort* outIds, int cap);

        // ABI 8: observer-safe public history used to infer created hidden cards.
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int st_creation_history(IntPtr eng, uint st, int observer, ushort* rememberedIds,
                                                            int* rememberedTemplates, int nRemembered, GwCreationTrace* output, int cap);

        // --- ABI 3: the play-out (gwent_engine_playout.h) ----------------------

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int gw_playout_tables(IntPtr eng, int* roles, int nRoles, double* fits, int nFits);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int st_playout(IntPtr eng, uint st, GwPlayoutSettings* settings, GwRng* rng, GwPlayoutResult* output);

        // --- ABI 4: the search (gwent_engine_search.h) --------------------------

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int search_agent_new(IntPtr eng, GwSearchAgent* agent, uint* output);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int search_agent_free(IntPtr eng, uint agent);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int tree_new(IntPtr eng, uint agent, uint* output);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int tree_free(IntPtr eng, uint tree);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int st_search(IntPtr eng, uint tree, uint live, GwSearchSettings* settings, int seed, int maxIterations,
                                                  int deadlineMs, GwSearchResult* output);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int tree_roots(IntPtr eng, uint tree, GwRootStat* output, int cap);

        public const int PlayoutEnded = 1, PlayoutCut = 2, PlayoutUnfinished = 3;

        public const uint StNone = 0xFFFFFFFFu;

        // st_run's events (GW_EV_*) and deliveries (GW_DELIVERY_*).
        public const int Delivered = 1, Idle = 2, Ended = 3, StepLimit = 4;
        public const int DeliveryRequest = 0, DeliveryMulligan = 1;

        // GwCard.flags (GW_CARD_*).
        public const int WaitingToDie = 1, InExecutionStack = 2, BeingPlayed = 4, CanBePlayed = 8, VisibleToSeat = 16, Alive = 32,
                         AmbushWaiting = 64;

        // GwTemplate.flags (GW_TPL_*).
        public const int TemplateAmbush = 1, TemplatePositional = 2, TemplateHasAbility = 4;

        // st_encode flags (GW_ENC_*) and sizes.
        public const int EncodeRoundStart = 1, EncodeFullState = 2;
        public const int EncodeGlobals = 124, EncodeCardFields = 7;

        // st_trace flags (GW_TRACE_*).
        public const int TraceLegal = 1, TraceState = 2;
    }

    public class NativeEngineException : Exception
    {
        public NativeEngineException(string message)
            : base(message)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwEv
    {
        public int Kind;
        public int Delivery;
        public int RequestId;
        public int RequestType;
        public int Player;
        public int TargetPlayer;
        public int Expired;
        public int CardIdToPlay;
        public int MinCount;
        public int MaxCount;
        public int SelectedCount;
        public int RoundIndex;
        public int CurrentPlayer;
        public fixed int Score[2];
        public fixed int Crowns[2];
        public fixed int Passed[2];
        public fixed int HandCount[2];
        public fixed int LeaderPlayable[2];
        public int Winner;
        public int Updates;
        public fixed int Reserved[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwOption
    {
        public int Kind;
        public int HasMove;
        public int CardId;
        public int Side;
        public int Location;
        public int Index;
        public int Hidden;
        public fixed int Reserved[1];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwRequest
    {
        public int Id;
        public int RequestType;
        public int Player;
        public int TargetPlayer;
        public int Expired;
        public fixed int Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwCard
    {
        public int Id;
        public int TemplateId;
        public int Owner;
        public int Location;
        public int Index;
        public int FromOwner, FromLocation, FromIndex;
        public int BasePower, PermanentPower, CurrentPower, Armor;
        public int Power;
        public uint Tokens;
        public int Timer;
        public int Visibility;
        public int Flags;
        public int PlayedBy;
        public int Faction;
        public fixed int Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwPlayer
    {
        public int Id;
        public int Status;
        public int Passed, Crowns, InitialMove, TurnsWithoutPlaying;
        public int Score;
        public fixed int RowScore[3];
        public fixed int RowToken[3];
        public int Hand, Deck, Graveyard;
        public int LeaderPlayable;
        public int Faction;
        public int EnabledActions, ForceDisabledActions, ForcePass;
        public fixed int Reserved[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwRound
    {
        public int Present;
        public int Finished, StartingPlayer, Winner, TurnIndex;
        public fixed int Scores[2];
        public fixed int Reserved[1];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwView
    {
        public int RoundIndex, CurrentPlayer, GameState;
        public int Ended, Winner;
        public int QueuedActions, ActiveInstances;
        public uint RngSeed, RngCalls;
        public GwPlayer P1, P2;
        public GwRound R0, R1, R2;
        public int CardCount;
        public int CardTotal;
        // ABI 2.
        public fixed int DeckSize[2];
        public int TurnsStarted;
        public int LastTurnPlayer;
        public int RoundsStarted;
        public fixed int Reserved[1];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwResult
    {
        public int Ended;
        public int Winner;
        public GwRound R0, R1, R2;
        public fixed int Crowns[2];
        // ABI 2.
        public int EndReason;
        public fixed int Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GwRng
    {
        public ulong Search;
        public ulong Style;
        public int StyleSeeded;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwPlayoutResult
    {
        public int Kind, Updates, Actions, RolloutTurns, ShownMismatches, Winner;
        public fixed int Reserved[2];
        public GwResult Result;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwTemplate
    {
        public int Id;
        public int Tier;
        public int Faction;
        public int CardType;
        public int Power, Armor;
        public uint Tokens;
        public int Availability;
        public int Flags;
        public int PassiveTriggers;
        public int NCopies;
        public fixed int Reserved[5];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwDeterminize
    {
        public int Observer;
        public int PlaceholderTemplate;
        public ushort* PlanCards;
        public int* PlanTemplates;
        public int PlanLen;
        public ushort* DeckOrder;
        public int DeckOrderLen;
        public int Seed;
        public int* InitialDecks;
        public int InitialDecksLen;
        public int OpponentDeckOrderLen;
        public ushort* OpponentDeckOrder;
        public int ArmedFaceDown;
    }

    // ABI 2: a position (CardPosition).
    [StructLayout(LayoutKind.Sequential)]
    public struct GwPos
    {
        public int Player;
        public int Location;
        public int Index;
    }

    // ABI 2: a request's payload.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwRequestInfo
    {
        public int Id;
        public int RequestType;
        public int Player;
        public int TargetPlayer;
        public int Expired;
        public int CardIdToPlay;
        public int MinCount;
        public int MaxCount;
        public int SelectedCount;
        public int NumMulligans;
        public int RequesterId;
        public int RequesterTemplate;
        public int AiHint;
        public int RevealChoices;
        public fixed int Reserved[6];
    }

    // ABI 2: one shown copy of a choice request (ids 1000 + i, not registered).
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwChoiceCard
    {
        public int Id;
        public int TemplateId;
        public int DefinitionTemplate;
        public int Power;
        public int Armor;
        public int OriginalId;
        public int OriginalOwner;
        public int VisibleToSeat;
        public fixed int Reserved[4];
    }
}
