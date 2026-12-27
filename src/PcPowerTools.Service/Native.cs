using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PcPowerTools.Service
{
    /// <summary>The Win32 calls that start a command as the signed-in user, or as SYSTEM.</summary>
    internal static partial class Native
    {
        public const uint NoSession = 0xFFFFFFFF;

        public const uint CreateUnicodeEnvironment = 0x00000400;
        public const uint ExtendedStartupInfoPresent = 0x00080000;
        public const uint CreateNoWindow = 0x08000000;
        public const int StartfUseShowWindow = 0x00000001;
        public const int StartfUseStdHandles = 0x00000100;
        public static readonly IntPtr ProcThreadAttributeHandleList = 0x00020002;

        [StructLayout(LayoutKind.Sequential)]
        public struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved;
            public IntPtr Desktop;
            public IntPtr Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short Reserved2Size;
            public IntPtr Reserved2;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StartupInfoEx
        {
            public StartupInfo StartupInfo;
            public IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }

        public const uint TokenDuplicate = 0x0002;
        public const uint TokenQuery = 0x0008;
        public const uint TokenAllAccess = 0x000F01FF;
        public const int SecurityImpersonation = 2;
        public const int TokenPrimary = 1;

        [LibraryImport("kernel32.dll")]
        public static partial IntPtr GetCurrentProcess();

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int impersonationLevel,
            int tokenType, out SafeAccessTokenHandle newToken);

        [LibraryImport("kernel32.dll")]
        public static partial uint WTSGetActiveConsoleSessionId();

        [LibraryImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

        [LibraryImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static unsafe partial bool GetUserProfileDirectoryW(SafeAccessTokenHandle token, char* profileDir, ref int size);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size,
            IntPtr previousValue, IntPtr returnSize);

        [LibraryImport("kernel32.dll")]
        public static partial void DeleteProcThreadAttributeList(IntPtr list);

        [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static unsafe partial bool CreateProcessAsUserW(SafeAccessTokenHandle token, string applicationName, char* commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags,
            IntPtr environment, string currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetExitCodeProcess(SafeWaitHandle process, out int exitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CloseHandle(IntPtr handle);
    }
}
