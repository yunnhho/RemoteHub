using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHub.Setup.Core
{
    public enum ExitKind { Success, RebootRequired, Failed }

    public static class ExitCodes
    {
        private const int RebootRequired = 3010, RebootStarted = 1641, AnotherInstallRunning = 1618, Cancelled = 1602;

        /// <summary>SQL Server setup reports 3010 in the low word of a negative code.</summary>
        public static ExitKind Classify(int code)
        {
            return code == 0 ? ExitKind.Success : (code & 0xFFFF) == RebootRequired || code == RebootStarted ? ExitKind.RebootRequired : ExitKind.Failed;
        }

        public static string Describe(string product, int code)
        {
            switch (code)
            {
                case AnotherInstallRunning: return "다른 프로그램이 설치 중입니다. 끝난 뒤 다시 시도하세요.";
                case Cancelled: return product + " 설치가 취소되었습니다.";
                default: return product + " 설치에 실패했습니다. (오류 코드 " + code.ToString(CultureInfo.InvariantCulture) + ")";
            }
        }
    }

    /// <summary>Setup log. Callers never pass passwords or enrollment codes.</summary>
    public sealed class SetupLog
    {
        private readonly object _lock = new object();

        public SetupLog(string filePath)
        {
            FilePath = filePath;
            Directory.CreateDirectory(Path.GetDirectoryName(filePath));
        }

        public string FilePath { get; private set; }

        public void Write(string message)
        {
            lock (_lock)
            {
                try { File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + message + Environment.NewLine, Encoding.UTF8); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { } // logging must not stop the installation
            }
        }
    }

    public sealed class ProcessResult
    {
        public ProcessResult(int exitCode, string output) { ExitCode = exitCode; Output = output; }
        public int ExitCode { get; private set; }
        public string Output { get; private set; }
    }

    public static class ProcessRunner
    {
        /// <summary>Runs hidden and waits. <paramref name="stdin"/> is sent as UTF-8; stdout and stderr are read as UTF-8.</summary>
        public static ProcessResult Run(string file, string arguments, string stdin)
        {
            var psi = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            var output = new StringBuilder();
            DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            using (var p = new Process { StartInfo = psi })
            {
                p.OutputDataReceived += collect;
                p.ErrorDataReceived += collect;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (stdin != null)
                {
                    var bytes = new UTF8Encoding(false).GetBytes(stdin);
                    try
                    {
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.BaseStream.Flush();
                    }
                    catch (IOException) { } // the child ended early: its exit code and output tell why
                }
                try { p.StandardInput.Close(); }
                catch (IOException) { }
                p.WaitForExit();
                lock (output) return new ProcessResult(p.ExitCode, output.ToString());
            }
        }
    }

    /// <summary>Files shipped next to the setup exe. Their SHA-256 list is embedded in the exe by tools/build-setup.ps1.</summary>
    public static class Payload
    {
        public const string FolderName = "payload";
        private const string ResourceName = "payload.sha256";

        /// <summary>"&lt;sha256 hex&gt; &lt;relative path&gt;" per line; empty when built without the script.</summary>
        public static Dictionary<string, string> ReadManifest(Assembly assembly)
        {
            using (var s = assembly.GetManifestResourceStream(ResourceName))
            {
                if (s == null) return new Dictionary<string, string>();
                using (var r = new StreamReader(s, Encoding.UTF8)) return ParseManifest(r.ReadToEnd());
            }
        }

        public static Dictionary<string, string> ParseManifest(string text)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var i = line.IndexOf(' ');
                if (i > 0) files[line.Substring(i + 1).Trim()] = line.Substring(0, i);
            }
            return files;
        }

        /// <summary>Null when the folder holds exactly the listed files, unchanged; else a Korean message naming the file.</summary>
        public static string Verify(string folder, Dictionary<string, string> manifest)
        {
            if (manifest.Count == 0) return "설치 파일 목록이 없는 개발용 빌드입니다. tools/build-setup.ps1로 만든 setup을 사용하세요.";
            if (!Directory.Exists(folder)) return "설치 파일 폴더(" + FolderName + ")가 없습니다.\n폴더 전체를 다시 복사하세요.";
            var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) // an added DLL would run with our rights
                if (!manifest.ContainsKey(path.Substring(root.Length)))
                    return "알 수 없는 파일이 있습니다: " + path.Substring(root.Length) + "\n본사에서 받은 원본 폴더를 사용하세요.";
            foreach (var f in manifest)
            {
                var path = Path.Combine(folder, f.Key);
                if (!File.Exists(path)) return "설치 파일이 없습니다: " + f.Key + "\n폴더 전체를 다시 복사하세요.";
                try
                {
                    if (!string.Equals(Hash(path), f.Value, StringComparison.OrdinalIgnoreCase))
                        return "설치 파일이 손상되었습니다: " + f.Key + "\n폴더 전체를 다시 복사하세요.";
                }
                catch (IOException ex) { return "설치 파일을 읽을 수 없습니다: " + f.Key + " (" + ex.Message + ")"; }
            }
            return null;
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "");
        }
    }

    /// <summary>Two setups at once would fight over the same service and folders.</summary>
    public static class SingleInstance
    {
        /// <summary>False when another setup is running on this PC. The mutex is held until the process ends.</summary>
        public static bool TryAcquire(string name, out System.Threading.Mutex mutex)
        {
            bool created;
            mutex = new System.Threading.Mutex(true, "Global\\" + name, out created);
            return created;
        }
    }

    public static class Folders
    {
        public static void Copy(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var f in Directory.GetFiles(source))
            {
                var copy = Path.Combine(target, Path.GetFileName(f));
                File.Copy(f, copy, true);
                File.SetAttributes(copy, FileAttributes.Normal); // read-only files from a DVD could not be replaced or deleted later
            }
            foreach (var d in Directory.GetDirectories(source)) Copy(d, Path.Combine(target, Path.GetFileName(d)));
        }
    }
}
