using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PcPowerTools.Core
{
    /// <summary>
    /// A pipe client's <see cref="ClientRights"/>, from its own Windows token: elevated (or with
    /// the Administrators group enabled) is <see cref="ClientRights.Admin"/>; an administrator's
    /// account running unelevated, whose token holds Administrators for deny only, is
    /// <see cref="ClientRights.Edit"/>; anyone else <see cref="ClientRights.Use"/>. The client
    /// must connect allowing at least identification, or it is taken for anyone else.
    /// </summary>
    public static partial class ClientIdentity
    {
        private const uint TokenQuery = 0x0008;
        private const int TokenGroupsClass = 2;
        private const int TokenElevationClass = 20;
        private const uint GroupEnabled = 0x4;
        private const uint GroupUseForDenyOnly = 0x10;

        private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

        /// <summary>The rights of whoever is at the other end of <paramref name="pipe"/>.</summary>
        public static ClientRights Of(NamedPipeServerStream pipe)
        {
            ArgumentNullException.ThrowIfNull(pipe);
            ClientRights rights = ClientRights.Use;
            try
            {
                pipe.RunAsClient(() =>
                {
                    if (!OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out SafeAccessTokenHandle token)) return;
                    using (token) rights = OfToken(token.DangerousGetHandle());
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Log.Info($"ClientIdentity: the client cannot be identified ({ex.Message}); it may only read and switch.");
            }
            return rights;
        }

        /// <summary>The rights this process would have as a client.</summary>
        public static ClientRights OfCurrentProcess()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return OfToken(identity.Token);
        }

        public static ClientRights OfToken(IntPtr token)
        {
            if (IsElevated(token)) return ClientRights.Admin;
            uint? administrators = AdministratorsAttributes(token);
            if (administrators is { } attributes)
            {
                if ((attributes & GroupEnabled) != 0) return ClientRights.Admin;
                if ((attributes & GroupUseForDenyOnly) != 0) return ClientRights.Edit;
            }
            return ClientRights.Use;
        }

        private static bool IsElevated(IntPtr token)
        {
            int elevated = 0;
            return GetTokenInformation(token, TokenElevationClass, ref elevated, sizeof(int), out _) && elevated != 0;
        }

        /// <summary>The attributes of the Administrators group in <paramref name="token"/>; null when it is not there.</summary>
        private static uint? AdministratorsAttributes(IntPtr token)
        {
            GetTokenInformation(token, TokenGroupsClass, IntPtr.Zero, 0, out int size);
            if (size <= 0) return null;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenGroupsClass, buffer, size, out _)) return null;
                int count = Marshal.ReadInt32(buffer);
                // TOKEN_GROUPS: a DWORD count, then SID_AND_ATTRIBUTES { PSID; DWORD } aligned to pointers.
                IntPtr entry = buffer + IntPtr.Size;
                for (int i = 0; i < count; i++, entry += 2 * IntPtr.Size)
                {
                    var sid = new SecurityIdentifier(Marshal.ReadIntPtr(entry));
                    if (sid == Administrators) return (uint)Marshal.ReadInt32(entry + IntPtr.Size);
                }
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [LibraryImport("kernel32.dll")]
        private static partial IntPtr GetCurrentThread();

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
            out SafeAccessTokenHandle token);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetTokenInformation(IntPtr token, int infoClass, ref int info, int length, out int returned);
    }
}
