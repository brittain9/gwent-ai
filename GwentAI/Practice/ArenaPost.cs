using System;
using System.Net;

namespace GwentAI.Practice
{
    // Posting an arena result to the local server's run (ArenaMatch.Report).
    // The server counts every post it receives (server/deploy/arena.py
    // record_result), so a post is sent again only when it never reached the
    // server: the connection was refused or the name did not resolve. An
    // answer, a timeout or a cut connection may follow a counted result and
    // ends the post. Engine-free, so GwentAI.Tests checks it.
    public static class ArenaPost
    {
        // The first post and up to three more.
        public const int Attempts = 4;

        // Posts and returns the outcome for the game record ("posted",
        // "posted on attempt N" or "not posted after N attempts: why"); never
        // throws. wait sleeps the given milliseconds before each retry.
        public static string Send(Func<string> post, Action<int> wait)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    post();
                    return attempt == 1 ? "posted" : $"posted on attempt {attempt}";
                }
                catch (Exception ex)
                {
                    if (attempt == Attempts || !Unsent(ex))
                    {
                        return $"not posted after {attempt} attempt{(attempt == 1 ? "" : "s")}: {ex.Message}";
                    }
                }
                wait(attempt * 1000);
            }
        }

        private static bool Unsent(Exception ex)
        {
            WebException web = ex as WebException;
            return web != null && (web.Status == WebExceptionStatus.ConnectFailure || web.Status == WebExceptionStatus.NameResolutionFailure);
        }
    }
}
