using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace RemoteHub.Protocol
{
    /// <summary>A file or folder to be packed cannot be read; the message (Korean, shown to the user) names it.</summary>
    public sealed class ZipSourceException : IOException
    {
        public ZipSourceException(string path, Exception inner)
            : base("읽을 수 없는 항목이 있어 압축하지 못했습니다: " + path + " (" + inner.Message + ")", inner) { }
    }

    /// <summary>Packs files and folders into a new .zip; used by the Agent (remote files) and the Console (local files).</summary>
    public static class ZipPacker
    {
        private const int BufferSize = 1024 * 1024;
        // The zip format stores DOS times; ZipArchiveEntry throws for years outside this range.
        private const int MinYear = 1980, MaxYear = 2107;

        /// <param name="temp">Unused path on the same drive: the zip is written there and renamed when complete</param>
        /// <param name="onProgress">Called often with (current path, bytes done, bytes in total); the total is 0 while listing. Throw from it to stop.</param>
        /// <exception cref="IOException">target exists (it is never replaced), a source cannot be read, or the disk is full; nothing is left behind</exception>
        public static void Create(IEnumerable<string> sources, string target, string temp, Action<string, long, long> onProgress)
        {
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("이미 같은 이름이 존재합니다: " + target);
            var entries = new List<Entry>();
            foreach (var source in sources) Collect(source, Path.GetFileName(source), entries, onProgress);

            try
            {
                // Created after listing: never packs itself.
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                    Write(entries, zip, onProgress);
                File.Move(temp, target);
            }
            catch
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (IsFileError(ex)) { /* the first error matters */ }
                throw;
            }
        }

        private sealed class Entry
        {
            public readonly string Path;
            public readonly string Name;
            public readonly long Size;
            public readonly bool IsDirectory;
            public Entry(string path, string name, long size, bool isDirectory) { Path = path; Name = name; Size = size; IsDirectory = isDirectory; }
        }

        private static void Collect(string path, string name, List<Entry> entries, Action<string, long, long> onProgress)
        {
            onProgress(path, 0, 0);
            FileSystemInfo[] children;
            try
            {
                if (!Directory.Exists(path))
                {
                    entries.Add(new Entry(path, name, new FileInfo(path).Length, false));
                    return;
                }
                entries.Add(new Entry(path, name + "/", 0, true));
                children = new DirectoryInfo(path).GetFileSystemInfos();
            }
            catch (Exception ex) when (IsFileError(ex)) { throw new ZipSourceException(path, ex); }
            foreach (var child in children)
            {
                // Links to folders are left out: they can point back up and never end.
                if (child is DirectoryInfo && (child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                Collect(child.FullName, name + "/" + child.Name, entries, onProgress);
            }
        }

        private static void Write(List<Entry> entries, ZipArchive zip, Action<string, long, long> onProgress)
        {
            long total = entries.Sum(e => e.Size), done = 0;
            var buffer = new byte[BufferSize];
            foreach (var e in entries)
            {
                // Fastest: the PC may be running production software at the same time.
                var entry = zip.CreateEntry(e.Name, CompressionLevel.Fastest);
                var modified = File.GetLastWriteTime(e.Path);
                if (modified.Year >= MinYear && modified.Year <= MaxYear) entry.LastWriteTime = modified;
                if (e.IsDirectory) continue;
                using (var source = Open(e.Path))
                using (var output = entry.Open())
                {
                    int n;
                    while ((n = Read(source, buffer, e.Path)) > 0)
                    {
                        output.Write(buffer, 0, n);
                        done += n;
                        onProgress(e.Path, Math.Min(done, total), total); // a log file may grow meanwhile
                    }
                }
            }
        }

        private static FileStream Open(string path)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (IsFileError(ex)) { throw new ZipSourceException(path, ex); }
        }

        private static int Read(FileStream source, byte[] buffer, string path)
        {
            try { return source.Read(buffer, 0, buffer.Length); }
            catch (IOException ex) { throw new ZipSourceException(path, ex); } // e.g. a locked region
        }

        private static bool IsFileError(Exception ex) { return ex is IOException || ex is UnauthorizedAccessException; }
    }
}
