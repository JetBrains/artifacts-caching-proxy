using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JetBrains.CachingProxy;

/// <summary>
/// Hard links, which .NET has no API for. One call per platform: <c>link(2)</c> from libc on Linux and macOS,
/// <c>CreateHardLinkW</c> on Windows. Only "the name is taken" is told apart from other failures, because it is
/// the one outcome a caller acts on (see <see cref="ContentStore"/>); every other error - an unsupported
/// filesystem, a different volume, a link-count limit, a vanished source - means "keep an unshared copy", so
/// the per-platform error numbers beyond that one never matter.
/// <para>Also the link count, which .NET does not expose either, so cleanup can tell a store copy no cache file
/// links to any more (see <see cref="GetLinkCount"/>).</para>
/// </summary>
internal static class HardLink
{
  public enum Result
  {
    Created,
    AlreadyExists,
    Failed,
  }

  // EEXIST is 17 on both Linux and macOS.
  private const int EEXIST = 17;
  private const int ERROR_FILE_EXISTS = 80;
  private const int ERROR_ALREADY_EXISTS = 183;

  /// <summary>Creates <paramref name="newLink"/> as another name for <paramref name="existingFile"/>.</summary>
  /// <param name="error">The OS error number on failure (errno, or a Win32 error code), else 0.</param>
  public static Result TryCreate(string existingFile, string newLink, out int error)
  {
    if (OperatingSystem.IsWindows())
    {
      if (CreateHardLinkW(newLink, existingFile, IntPtr.Zero))
      {
        error = 0;
        return Result.Created;
      }

      error = Marshal.GetLastPInvokeError();
      return error is ERROR_ALREADY_EXISTS or ERROR_FILE_EXISTS ? Result.AlreadyExists : Result.Failed;
    }

    if (link(existingFile, newLink) == 0)
    {
      error = 0;
      return Result.Created;
    }

    error = Marshal.GetLastPInvokeError();
    return error == EEXIST ? Result.AlreadyExists : Result.Failed;
  }

  /// <summary>
  /// How many names <paramref name="path"/> has, or null where that cannot be read - a missing file, or a
  /// platform or C library without the call. Read through a fixed-layout record on each platform, so no
  /// per-architecture struct is declared: <c>statx</c> on Linux (one layout on every architecture),
  /// <c>stat</c> on macOS (64-bit-inode layout), <c>GetFileInformationByHandle</c> on Windows.
  /// </summary>
  public static uint? GetLinkCount(string path)
  {
    try
    {
      if (OperatingSystem.IsLinux())
      {
        // struct statx is 256 bytes; stx_nlink is the __u32 at offset 16.
        var buffer = new byte[256];
        return statx(AT_FDCWD, path, 0, STATX_NLINK, buffer) == 0
          ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(16))
          : null;
      }

      if (OperatingSystem.IsMacOS())
      {
        // struct stat (64-bit inodes) is 144 bytes; st_nlink is the uint16 at offset 6.
        var buffer = new byte[256];
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
          ? stat_inode64(path, buffer)
          : stat(path, buffer);
        return result == 0 ? BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(6)) : null;
      }

      if (OperatingSystem.IsWindows())
      {
        // BY_HANDLE_FILE_INFORMATION is 52 bytes; nNumberOfLinks is the DWORD at offset 40.
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[52];
        return GetFileInformationByHandle(handle, buffer)
          ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(40))
          : null;
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
    {
    }

    return null;
  }

  private const int AT_FDCWD = -100;
  private const uint STATX_NLINK = 0x4;

  [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
  private static extern int statx(int dirFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask,
    byte[] buffer);

  [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
  private static extern int stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

  // On x86-64 macOS the plain symbol keeps the legacy 32-bit-inode layout for binary compatibility.
  [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
  private static extern int stat_inode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, byte[] information);

  // "libc" resolves to the C library on both Linux (libc.so.6) and macOS (libSystem).
  [DllImport("libc", EntryPoint = "link", SetLastError = true)]
  private static extern int link(
    [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

  [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = CharSet.Unicode)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
}
