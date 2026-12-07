using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MbdGitTool.Host.Services;

/// <summary>
/// 旧版 Token 加解密（Windows DPAPI，CurrentUser），仅用于安全迁移旧版 token.bin/config.json。
/// 新配置使用 Windows Credential Manager，不再持久化 DPAPI Token。
/// </summary>
public static class TokenStore
{
    private const string FileName = "token.bin";

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MbdGitTool");

    private static string FilePath => Path.Combine(DirectoryPath, FileName);

    internal static string LegacyPathForConfig(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, FileName);

    internal static string? LoadForConfig(string configPath)
    {
        try
        {
            var path = LegacyPathForConfig(configPath);
            return File.Exists(path) ? Unprotect(Convert.ToBase64String(File.ReadAllBytes(path))) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool DeleteLegacyForConfig(string configPath)
    {
        try
        {
            File.Delete(LegacyPathForConfig(configPath));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string? Protect(string token)
    {
        var buffer = Encoding.UTF8.GetBytes(token);
        var input = new DataBlob { Size = buffer.Length, Data = Marshal.AllocHGlobal(buffer.Length) };
        try
        {
            Marshal.Copy(buffer, 0, input.Data, buffer.Length);
            if (!CryptProtectData(ref input, "MbdGitTool PAT", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                return null;
            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                return Convert.ToBase64String(bytes);
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            Marshal.FreeHGlobal(input.Data);
        }
    }

    internal static string? Unprotect(string protectedToken)
    {
        byte[] buffer;
        try { buffer = Convert.FromBase64String(protectedToken); }
        catch (FormatException) { return null; }
        if (buffer.Length == 0) return null;

        var input = new DataBlob { Size = buffer.Length, Data = Marshal.AllocHGlobal(buffer.Length) };
        try
        {
            Marshal.Copy(buffer, 0, input.Data, buffer.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                return null;
            try
            {
                var bytes = new byte[output.Size];
                try
                {
                    Marshal.Copy(output.Data, bytes, 0, output.Size);
                    return Encoding.UTF8.GetString(bytes);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            Marshal.FreeHGlobal(input.Data);
        }
    }

    public static string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var input = new DataBlob();
            var buffer = File.ReadAllBytes(FilePath);
            input.Size = buffer.Length;
            input.Data = Marshal.AllocHGlobal(buffer.Length);
            try
            {
                Marshal.Copy(buffer, 0, input.Data, buffer.Length);
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                    return null;
                try
                {
                    var bytes = new byte[output.Size];
                    Marshal.Copy(output.Data, bytes, 0, output.Size);
                    return Encoding.UTF8.GetString(bytes);
                }
                finally
                {
                    if (output.Data != IntPtr.Zero) LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            return null;
        }
    }

    public static bool Save(string? token)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            if (string.IsNullOrWhiteSpace(token))
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
                return true;
            }

            var buffer = Encoding.UTF8.GetBytes(token.Trim());
            var input = new DataBlob { Size = buffer.Length, Data = Marshal.AllocHGlobal(buffer.Length) };
            try
            {
                Marshal.Copy(buffer, 0, input.Data, buffer.Length);
                if (!CryptProtectData(ref input, "MbdGitTool PAT", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                    return false;
                try
                {
                    var bytes = new byte[output.Size];
                    Marshal.Copy(output.Data, bytes, 0, output.Size);
                    File.WriteAllBytes(FilePath, bytes);
                    return true;
                }
                finally
                {
                    if (output.Data != IntPtr.Zero) LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            return false;
        }
    }
}
