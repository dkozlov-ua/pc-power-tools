using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The scripts folder: one file for each stored script (<see cref="StoredScript"/>), written
    /// by the service from the settings whenever they change, so the settings are the one
    /// source and the folder always matches them. In the installed service it is
    /// %ProgramData%\PcPowerTools\scripts, which only administrators can change
    /// (<see cref="DataFolderGuard"/>).
    ///
    /// Files are written with Windows line ends, and a .ps1 or .psm1 with a UTF-8 byte order
    /// mark, without which Windows PowerShell reads it in the ANSI code page. A file the
    /// settings no longer name is deleted; a script whose name is not a usable file name, or
    /// is the same as an earlier one's, is not written.
    /// </summary>
    public sealed class ScriptFolder(string directory)
    {
        private static readonly UTF8Encoding Bom = new(encoderShouldEmitUTF8Identifier: true);
        private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public string Directory { get; } = directory;

        /// <summary>The scripts that get a file: a usable name, the first of its name.</summary>
        public static IReadOnlyList<StoredScript> Written(AppSettings settings)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return settings.Scripts.Where(s => ScriptNames.IsValid(s.Name) && names.Add(s.Name)).ToList();
        }

        /// <summary>Makes the folder hold exactly the settings' scripts. Never throws: a failure is logged.</summary>
        public void Sync(AppSettings settings)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                IReadOnlyList<StoredScript> scripts = Written(settings);
                foreach (StoredScript script in scripts)
                {
                    string path = Path.Combine(Directory, script.Name);
                    byte[] wanted = Encode(script);
                    if (File.Exists(path) && !IsLink(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(wanted)) continue;
                    WriteAtomic(path, wanted);
                    Log.Info($"ScriptFolder: wrote {path}.");
                }

                var keep = scripts.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string file in System.IO.Directory.EnumerateFileSystemEntries(Directory))
                {
                    if (keep.Contains(Path.GetFileName(file))) continue;
                    // Only plain files are deleted, never through a link, never a folder.
                    if (System.IO.Directory.Exists(file) || IsLink(file)) continue;
                    File.Delete(file);
                    Log.Info($"ScriptFolder: deleted {file}, which no stored script names.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error($"ScriptFolder: could not update {Directory}: {ex.Message}");
            }
        }

        internal static byte[] Encode(StoredScript script)
        {
            string text = script.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            string extension = Path.GetExtension(script.Name);
            bool bom = extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase) || extension.Equals(".psm1", StringComparison.OrdinalIgnoreCase);
            var encoding = bom ? Bom : NoBom;
            return [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static void WriteAtomic(string path, byte[] bytes)
        {
            string temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
