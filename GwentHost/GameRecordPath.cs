using System;
using System.IO;
using System.Linq;

namespace GwentHost
{
    // Where a recorded game lives, as a dump row names it. A game record sits in a directory under the
    // repository's `data` directory (data/human-games, data/human-games), so a row's `folder` is the
    // path from the repository to that directory, written with '/', and `folder` + `game` (the file name)
    // open the record from the repository root with no search:
    //   Path.Combine(GameRecordPath.Repository(dir), row.folder, row.game)
    // The repository is the directory that holds the nearest `data` directory above the path. The paths are
    // taken as written (no symlink is resolved), so `data/human-games` may be a link to another disk. A path
    // with no `data` directory above it is refused: a row that cannot name its record is worse than no row.
    internal static class GameRecordPath
    {
        // The repository root above a games directory (or a record in it).
        public static string Repository(string path)
        {
            Split(path, out string root, out string[] parts, out int data);
            return root + string.Join(Path.DirectorySeparatorChar.ToString(), parts.Take(data).ToArray());
        }

        // The directory of a game record, from the repository: "data/human-games", "data/human-games".
        public static string Folder(string file)
        {
            Split(Path.GetDirectoryName(Path.GetFullPath(file)), out string root, out string[] parts, out int data);
            return string.Join("/", parts.Skip(data).ToArray());
        }

        private static void Split(string path, out string root, out string[] parts, out int data)
        {
            string full = Path.GetFullPath(path);
            root = Path.GetPathRoot(full);
            parts = full.Substring(root.Length).Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            data = Array.LastIndexOf(parts, "data");
            if (data < 0)
            {
                throw new ArgumentException($"{path} is not under a data directory: a dump names a game by its folder from the repository");
            }
        }
    }
}
