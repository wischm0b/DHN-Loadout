using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;

// .NET Framework 4.8 lacks several newer APIs and compiler support types. This file provides the few
// the launcher needs, so the program runs on the framework built into every Windows 10/11 installation.

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace System
{
    internal readonly struct Index : IEquatable<Index>
    {
        private readonly int value;
        public Index(int value, bool fromEnd = false)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            this.value = fromEnd ? ~value : value;
        }
        public static Index Start => new(0);
        public static Index End => new(0, true);
        public int Value => value < 0 ? ~value : value;
        public bool IsFromEnd => value < 0;
        public int GetOffset(int length) => IsFromEnd ? length - ~value : value;
        public static implicit operator Index(int value) => new(value);
        public bool Equals(Index other) => value == other.value;
        public override bool Equals(object? obj) => obj is Index other && Equals(other);
        public override int GetHashCode() => value;
    }

    internal readonly struct Range : IEquatable<Range>
    {
        public Range(Index start, Index end) { Start = start; End = end; }
        public Index Start { get; }
        public Index End { get; }
        public static Range StartAt(Index start) => new(start, Index.End);
        public static Range EndAt(Index end) => new(Index.Start, end);
        public static Range All => new(Index.Start, Index.End);
        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            int start = Start.GetOffset(length), end = End.GetOffset(length);
            if ((uint)end > (uint)length || (uint)start > (uint)end) throw new ArgumentOutOfRangeException(nameof(length));
            return (start, end - start);
        }
        public bool Equals(Range other) => Start.Equals(other.Start) && End.Equals(other.End);
        public override bool Equals(object? obj) => obj is Range other && Equals(other);
        public override int GetHashCode() => Start.GetHashCode() * 31 + End.GetHashCode();
    }
}

namespace DHN.Launcher
{
    internal static class Compat
    {
        public static string ToHex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");

        public static byte[] Sha256(byte[] data) { using var sha = SHA256.Create(); return sha.ComputeHash(data); }

        public static byte[] Sha256(Stream stream) => Sha256(stream, CancellationToken.None);

        private static byte[] Sha256(Stream stream, CancellationToken cancellationToken)
        {
            using var sha = SHA256.Create();
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return sha.Hash!;
        }

        // Hashes on the thread pool and honours cancellation between 1 MiB blocks.
        public static Task<byte[]> Sha256Async(Stream stream, CancellationToken cancellationToken = default) =>
            Task.Run(() => Sha256(stream, cancellationToken), cancellationToken);

        public static void MoveOverwrite(string source, string destination)
        {
            if (File.Exists(destination)) File.Replace(source, destination, null, true);
            else File.Move(source, destination);
        }

        public static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;
        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

        public static string GetRelativePath(string relativeTo, string path)
        {
            string root = Path.GetFullPath(relativeTo).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException(L.T("Pfad liegt außerhalb des Basisordners.", "Path is outside the base folder."), nameof(path));
            return full.Substring(root.Length);
        }

        public static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        public static bool TryCreateMail(string? value, out System.Net.Mail.MailAddress address)
        {
            try { address = new System.Net.Mail.MailAddress(value ?? ""); return true; }
            catch (FormatException) { address = null!; return false; }
            catch (ArgumentException) { address = null!; return false; }
        }

        public static Task<byte[]> ReadAllBytesAsync(string path) => Task.Run(() => File.ReadAllBytes(path));
        public static Task WriteAllBytesAsync(string path, byte[] bytes) => Task.Run(() => File.WriteAllBytes(path, bytes));
    }

    internal static class CompatExtensions
    {
        public static async Task<T> WaitAsync<T>(this Task<T> task, TimeSpan timeout)
        {
            if (await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false) != task) throw new TimeoutException();
            return await task.ConfigureAwait(false);
        }

        public static async Task ReadExactlyAsync(this Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, cancellationToken);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        public static Task<Stream> ReadAsStreamAsync(this HttpContent content, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return content.ReadAsStreamAsync();
        }

        public static bool Contains(this string value, char c) => value.IndexOf(c) >= 0;
        public static bool Contains(this string value, string part, StringComparison comparison) => value.IndexOf(part, comparison) >= 0;
        public static string[] Split(this string value, char separator, StringSplitOptions options) => value.Split(new[] { separator }, options);
        public static bool StartsWith(this string value, char c) => value.Length != 0 && value[0] == c;
        public static bool EndsWith(this string value, char c) => value.Length != 0 && value[value.Length - 1] == c;

        public static TSource? MaxBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> key) =>
            source.OrderByDescending(key).FirstOrDefault();
        public static TSource? MinBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> key) =>
            source.OrderBy(key).FirstOrDefault();
        public static IEnumerable<TSource> DistinctBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> key)
        {
            var seen = new HashSet<TKey>();
            foreach (var item in source) if (seen.Add(key(item))) yield return item;
        }
        public static TValue? GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key) =>
            dictionary.TryGetValue(key, out var value) ? value : default;
        public static TValue? GetValueOrDefault<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
            dictionary.TryGetValue(key, out var value) ? value : default;
        public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
        { key = pair.Key; value = pair.Value; }
    }

    // Incremental SHA-256 for uploads, replacing IncrementalHash from newer .NET versions.
    internal sealed class IncrementalSha256 : IDisposable
    {
        private readonly SHA256 sha = SHA256.Create();
        public void AppendData(byte[] data) => sha.TransformBlock(data, 0, data.Length, null, 0);
        public byte[] GetHashAndReset() { sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); return sha.Hash!; }
        public void Dispose() => sha.Dispose();
    }

    // The modern Windows folder picker (IFileOpenDialog with FOS_PICKFOLDERS); WPF on .NET Framework has none.
    internal sealed class OpenFolderDialog
    {
        public string Title { get; set; } = "";
        public string InitialDirectory { get; set; } = "";
        public string FolderName { get; private set; } = "";

        public bool? ShowDialog(Window? owner = null)
        {
            var dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
            try
            {
                dialog.GetOptions(out uint options);
                dialog.SetOptions(options | 0x20 /* FOS_PICKFOLDERS */ | 0x40 /* FOS_FORCEFILESYSTEM */ | 0x800 /* FOS_PATHMUSTEXIST */);
                if (Title.Length != 0) dialog.SetTitle(Title);
                if (InitialDirectory.Length != 0 && Directory.Exists(InitialDirectory) &&
                    SHCreateItemFromParsingName(InitialDirectory, IntPtr.Zero, typeof(IShellItem).GUID, out var folder) == 0)
                    dialog.SetFolder(folder);
                IntPtr handle = owner == null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
                int result = dialog.Show(handle);
                if (result == unchecked((int)0x800704C7)) return false; // cancelled
                if (result != 0) Marshal.ThrowExceptionForHR(result);
                dialog.GetResult(out var item);
                item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out IntPtr path);
                try { FolderName = Marshal.PtrToStringUni(path) ?? ""; }
                finally { Marshal.FreeCoTaskMem(path); }
                return FolderName.Length != 0;
            }
            finally { Marshal.ReleaseComObject(dialog); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogCoClass { }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int place);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int result);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
            void GetResults(out IntPtr items);
            void GetSelectedItems(out IntPtr items);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint type, out IntPtr name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }
    }
}
