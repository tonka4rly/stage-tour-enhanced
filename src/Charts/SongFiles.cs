using System;
using System.IO;
using System.Linq;

namespace StageTourEnhanced.Charts
{
    /// Song folders are mostly made on Windows, where "Song.ini" and "song.ini" are the same file. On Linux they aren't.
    public static class SongFiles
    {
        /// The path of this file in the folder, whatever its upper and lower case, or null. The exact name comes first.
        public static string Find(string dir, string name)
        {
            var exact = Path.Combine(dir, name);
            if (Readable(exact)) return exact;
            if (!Directory.Exists(dir)) return null;
            return Directory.GetFiles(dir)
                .Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase) && Readable(f))
                .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
        }

        // File.Exists also says yes to a link whose target is gone.
        private static bool Readable(string path) =>
            File.Exists(path) && (new FileInfo(path).LinkTarget == null || File.ResolveLinkTarget(path, true)?.Exists == true);

        /// Whether two paths are the same one: upper and lower case only differ outside Windows.
        public static StringComparer PathComparer(bool windows) => windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
