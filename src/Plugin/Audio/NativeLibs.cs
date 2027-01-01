using System;
using System.IO;
using System.Runtime.InteropServices;

namespace StageTourEnhanced.Audio
{
    /// Finds the game's own native libraries (FMOD, Opus, Sentry) on Windows, Proton and native Linux.
    internal static class NativeLibs
    {
        /// File names to try for a library, or null if it isn't one of the game's.
        internal static string[] FileNames(string name, bool windows) => name switch
        {
            "fmodstudio" or "sentry" => new[] { windows ? name + ".dll" : "lib" + name + ".so" },
            // The distribution's own copy is usually only there under its versioned name.
            "opus" => windows ? new[] { "opus.dll" } : new[] { "libopus.so", "libopus.so.0" },
            _ => null,
        };

        /// The library's handle, or zero to let .NET look for it by itself.
        internal static IntPtr Resolve(string name, string gameDataPath)
        {
            bool windows = OperatingSystem.IsWindows();
            var files = FileNames(name, windows);
            if (files == null) return IntPtr.Zero;
            // The copy the game has loaded already: FMOD handles are only valid in that one.
            if (windows)
                foreach (var file in files)
                {
                    var loaded = GetModuleHandleW(file);
                    if (loaded != IntPtr.Zero) return loaded;
                }
            // On Linux, loading the same file again gives the copy that's already loaded.
            if (!string.IsNullOrEmpty(gameDataPath))
                foreach (var dir in new[] { Path.Combine(gameDataPath, "Plugins", "x86_64"), Path.Combine(gameDataPath, "Plugins") })
                    foreach (var file in files)
                    {
                        var full = Path.Combine(dir, file);
                        if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle)) return handle;
                    }
            // Only Opus is looked for in the system: a second FMOD would accept none of the game's handles.
            // (Zero leaves the name to .NET's own search.)
            if (name == "opus")
                foreach (var file in files)
                    if (NativeLibrary.TryLoad(file, out var handle)) return handle;
            return IntPtr.Zero;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
    }
}
