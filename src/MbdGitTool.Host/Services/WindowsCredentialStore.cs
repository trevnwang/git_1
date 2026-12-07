using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MbdGitTool.Host.Services;

public interface ICredentialStore
{
    bool TryRead(string target, out string? secret);
    bool TryWrite(string target, string secret);
    bool TryDelete(string target);
}

public sealed class WindowsCredentialStore : ICredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumCredentialBytes = 5120;

    public static WindowsCredentialStore Instance { get; } = new();

    private WindowsCredentialStore()
    {
    }

    public bool TryRead(string target, out string? secret)
    {
        secret = null;
        if (!GiteaCredentialReference.IsManagedTarget(target))
            return false;
        if (!CredRead(target, GenericCredential, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
                return true;
            HostLog.Warn($"Windows Credential Manager read failed (error={error}).");
            return false;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.Type != GenericCredential
                || !string.Equals(credential.TargetName, target, StringComparison.Ordinal)
                || credential.CredentialBlobSize > MaximumCredentialBytes
                || (credential.CredentialBlobSize > 0 && credential.CredentialBlob == IntPtr.Zero))
            {
                HostLog.Warn("Windows Credential Manager returned an invalid credential entry.");
                return false;
            }

            var bytes = new byte[credential.CredentialBlobSize];
            try
            {
                if (bytes.Length > 0)
                    Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                secret = new UTF8Encoding(false, true).GetString(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                HostLog.Warn("Windows Credential Manager returned an invalid UTF-8 credential.");
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    public bool TryWrite(string target, string secret)
    {
        if (!GiteaCredentialReference.IsManagedTarget(target) || secret is null)
            return false;

        var bytes = Encoding.UTF8.GetBytes(secret);
        if (bytes.Length > MaximumCredentialBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            HostLog.Warn("Windows Credential Manager credential exceeds the supported size.");
            return false;
        }

        var blob = IntPtr.Zero;
        try
        {
            if (bytes.Length > 0)
            {
                blob = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, blob, bytes.Length);
            }

            var credential = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = target,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = "MbdGitTool"
            };
            if (CredWrite(ref credential, 0))
                return true;

            HostLog.Warn($"Windows Credential Manager write failed (error={Marshal.GetLastWin32Error()}).");
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (blob != IntPtr.Zero)
            {
                for (var index = 0; index < bytes.Length; index++)
                    Marshal.WriteByte(blob, index, 0);
                Marshal.FreeHGlobal(blob);
            }
        }
    }

    public bool TryDelete(string target)
    {
        if (!GiteaCredentialReference.IsManagedTarget(target))
        {
            HostLog.Warn("Refused to delete a credential outside the MbdGitTool Gitea target namespace.");
            return false;
        }
        if (CredDelete(target, GenericCredential, 0))
            return true;

        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound)
            return true;
        HostLog.Warn($"Windows Credential Manager delete failed (error={error}).");
        return false;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }
}

internal static class GiteaCredentialReference
{
    private const string Prefix = "MbdGitTool:Gitea:";

    public static string Create(string baseUrl, string org)
    {
        var scope = Scope(baseUrl, org);
        return Prefix + scope + ":" + Guid.NewGuid().ToString("N");
    }

    public static bool Matches(string? target, string? baseUrl, string? org)
    {
        if (target is null
            || !IsManagedTarget(target)
            || string.IsNullOrWhiteSpace(baseUrl)
            || string.IsNullOrWhiteSpace(org))
            return false;
        try
        {
            return target.StartsWith(Prefix + Scope(baseUrl, org) + ":", StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool IsManagedTarget(string? target)
    {
        if (target is null || !target.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var parts = target[Prefix.Length..].Split(':');
        return parts.Length == 2
            && parts[0].Length == 64
            && parts[0].All(Uri.IsHexDigit)
            && Guid.TryParseExact(parts[1], "N", out _);
    }

    private static string Scope(string baseUrl, string org)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Credential scope must use an HTTP(S) URL without user info.", nameof(baseUrl));

        var scope = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            + uri.AbsolutePath.TrimEnd('/')
            + "\n"
            + org.Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }
}
