using System;
using System.Runtime.InteropServices;

namespace JetBrains.CachingProxy;

/// <summary>
/// Hard links, which .NET has no API for. One call per platform: <c>link(2)</c> from libc on Linux and macOS,
/// <c>CreateHardLinkW</c> on Windows. Only "the name is taken" is told apart from other failures, because it is
/// the one outcome a caller acts on (see <see cref="ContentStore"/>); every other error - an unsupported
/// filesystem, a different volume, a link-count limit, a vanished source - means "keep an unshared copy", so
/// the per-platform error numbers beyond that one never matter.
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

  // "libc" resolves to the C library on both Linux (libc.so.6) and macOS (libSystem).
  [DllImport("libc", EntryPoint = "link", SetLastError = true)]
  private static extern int link(
    [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

  [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = CharSet.Unicode)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
}
