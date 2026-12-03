using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Translate.Core;

namespace Translate.Extension;

// Generic credentials live in the current Windows user's vault. The hashed target
// scopes each secret to one Baidu account or normalized AI service origin.
internal static class CredentialStore
{
    private const uint Generic = 1;
    private const uint LocalMachinePersistence = 2;
    private const int NotFound = 1168;

    internal static string Target(EngineId engine, string binding) =>
        "XingHaiHuShen.PowerToys.Translate/" + engine + "/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));

    internal static string? Read(EngineId engine, string binding)
    {
        if (string.IsNullOrWhiteSpace(binding)) return null;
        if (!CredRead(Target(engine, binding), Generic, 0, out var ptr))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var entry = Marshal.PtrToStructure<NativeCredential>(ptr);
            if (entry.BlobSize == 0 || entry.Blob == IntPtr.Zero) return null;
            return Marshal.PtrToStringUni(entry.Blob, checked((int)entry.BlobSize / 2));
        }
        finally { CredFree(ptr); }
    }

    internal static void Set(EngineId engine, string binding, string? secret)
    {
        if (string.IsNullOrWhiteSpace(binding)) throw new ArgumentException("缺少凭据所绑定的账号或服务地址。");
        string target = Target(engine, binding);
        if (string.IsNullOrEmpty(secret))
        {
            if (!CredDelete(target, Generic, 0))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != NotFound) throw new Win32Exception(error);
            }
            return;
        }
        int bytes = checked(secret.Length * sizeof(char));
        if (bytes > 2560) throw new ArgumentException("密钥超过 Windows 凭据管理器的长度上限。");
        IntPtr blob = Marshal.StringToCoTaskMemUni(secret);
        try
        {
            var entry = new NativeCredential
            {
                Type = Generic, Target = target, BlobSize = (uint)bytes,
                Blob = blob, Persist = LocalMachinePersistence, UserName = "Translate"
            };
            if (!CredWrite(ref entry, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        internal uint Flags, Type;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Target, Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal uint BlobSize;
        internal IntPtr Blob;
        internal uint Persist, AttributeCount;
        internal IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CredReadW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr ptr);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential entry, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CredDeleteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr ptr);
}
