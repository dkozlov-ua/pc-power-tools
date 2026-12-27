using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PcPowerTools.Core
{
    /// <summary>
    /// UPS Tools' sharing code, in a file of its own beside settings.json. Any user of the PC may
    /// read the data folder, and every client gets the settings, while whoever has the code can
    /// also pose as a UPS to the other devices that have it (UPS Tools runs shutdown scripts on
    /// what they say). So it is encrypted for the account the service runs as (SYSTEM, once
    /// installed) with Windows' data protection, and clients can set it but never read it back.
    /// </summary>
    internal sealed partial class UpsCodeStore(string path)
    {
        private const int MaxFileBytes = 16 * 1024;

        /// <summary>The saved code, normalized; null when there is none. <paramref name="problem"/> says when one is there but unreadable.</summary>
        public string? Load(out string? problem)
        {
            problem = null;
            if (!File.Exists(path)) return null;
            try
            {
                byte[] sealedCode = Convert.FromBase64String(TextFileStore.ReadBounded(path, MaxFileBytes, MaxFileBytes));
                string? code = UpsSharingCode.Normalize(Encoding.ASCII.GetString(Transform(sealedCode, protect: false)));
                if (code != null) return code;
                Log.Error($"UpsCodeStore: {path} holds no sharing code.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                           or FormatException or CryptographicException)
            {
                Log.Error($"UpsCodeStore: could not read {path}: {ex.Message}");
            }
            problem = "The saved sharing code could not be read. Enter it again.";
            return null;
        }

        /// <summary>Saves a normalized code, or deletes the saved one. Throws when it cannot.</summary>
        public void Save(string? code)
        {
            if (code == null) File.Delete(path);
            else TextFileStore.WriteAtomic(path, Convert.ToBase64String(Transform(Encoding.ASCII.GetBytes(code), protect: true)));
        }

        private static byte[] Transform(byte[] data, bool protect)
        {
            const uint uiForbidden = 0x1; // a service has nobody to ask
            GCHandle pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new DataBlob { Size = data.Length, Data = pinned.AddrOfPinnedObject() };
                DataBlob output;
                bool done = protect
                    ? CryptProtectData(in input, "PC power tools", 0, 0, 0, uiForbidden, out output)
                    : CryptUnprotectData(in input, 0, 0, 0, 0, uiForbidden, out output);
                if (!done) throw new CryptographicException(Marshal.GetLastPInvokeError());
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                pinned.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public nint Data;
        }

        [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CryptProtectData(in DataBlob input, string description, nint entropy, nint reserved, nint prompt,
            uint flags, out DataBlob output);

        [LibraryImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CryptUnprotectData(in DataBlob input, nint description, nint entropy, nint reserved, nint prompt,
            uint flags, out DataBlob output);

        [LibraryImport("kernel32.dll")]
        private static partial nint LocalFree(nint memory);
    }
}
