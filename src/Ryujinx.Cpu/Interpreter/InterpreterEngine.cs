using ARMeilleure.Memory;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Runtime indicator of which CPU backend is active for the current session.
    /// Exported to the iOS performance overlay so JIT vs Interpreter is shown honestly.
    /// </summary>
    public enum ActiveCpuEngineKind
    {
        None = 0,
        Jit = 1,
        Interpreter = 2,
        Hypervisor = 3,
    }

    public static class ActiveCpuEngineState
    {
        private static readonly object _crashLock = new();
        private static volatile int _currentKind;
        private static volatile string _lastFaultDetail = string.Empty;
        private static volatile string _crashLogPath = string.Empty;
        private static volatile string _logsDirPath = string.Empty;

        public static ActiveCpuEngineKind Current
        {
            get => (ActiveCpuEngineKind)_currentKind;
            set => _currentKind = (int)value;
        }

        public static string LastFaultDetail => _lastFaultDetail;

        public static string CrashLogPath
        {
            get => _crashLogPath;
            set => _crashLogPath = value ?? string.Empty;
        }

        public static string LogsDirPath
        {
            get => _logsDirPath;
            set => _logsDirPath = value ?? string.Empty;
        }

        /// <summary>
        /// Optional host callback invoked when a guest thread encounters an unrecoverable
        /// <c>UndefinedInstructionException</c> so the UI host can cleanly stop emulation
        /// and display the crash report instead of terminating the app process.
        /// </summary>
        public static Action<string> RequestEmulationAbort { get; set; }

        public static void RecordFault(string detail)
        {
            _lastFaultDetail = detail ?? string.Empty;
        }

        public static void ClearFault()
        {
            _lastFaultDetail = string.Empty;
        }

        /// <summary>
        /// Writes an atomic, self-contained crash report to <see cref="CrashLogPath"/>
        /// (typically <c>Documents/Logs/last-crash.log</c> on iOS) so the Swift UI can
        /// display an actionable crash modal with a Copy button on exit or next launch.
        /// </summary>
        public static void WriteCrashReport(string title, string detail)
        {
            string targetPath = _crashLogPath;
            if (string.IsNullOrEmpty(targetPath))
            {
                return;
            }

            lock (_crashLock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var sb = new StringBuilder(2048);
                    sb.AppendLine($"Switchium-iOS Crash Report ({DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC)");
                    sb.AppendLine($"Summary: {title}");
                    sb.AppendLine($"CPU Engine: {Current}");
                    sb.AppendLine();

                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        sb.AppendLine(detail.TrimEnd());
                        sb.AppendLine();
                    }

                    string fault = _lastFaultDetail;
                    if (!string.IsNullOrWhiteSpace(fault) && (detail == null || !detail.Contains(fault, StringComparison.Ordinal)))
                    {
                        sb.AppendLine("--- Last CPU Fault Context ---");
                        sb.AppendLine(fault.TrimEnd());
                        sb.AppendLine();
                    }

                    string tail = ReadRecentSessionLogTail(_logsDirPath, targetPath, maxLines: 40);
                    if (!string.IsNullOrWhiteSpace(tail))
                    {
                        sb.AppendLine("--- Recent Session Log (tail) ---");
                        sb.AppendLine(tail);
                    }

                    string tmpPath = targetPath + ".tmp";
                    File.WriteAllText(tmpPath, sb.ToString(), Encoding.UTF8);
                    File.Move(tmpPath, targetPath, overwrite: true);
                }
                catch
                {
                    // Never throw secondary errors from a crash reporter.
                }
            }
        }

        private static string ReadRecentSessionLogTail(string logsDir, string excludePath, int maxLines)
        {
            if (string.IsNullOrEmpty(logsDir) || !Directory.Exists(logsDir))
            {
                return string.Empty;
            }

            try
            {
                string fullExclude = Path.GetFullPath(excludePath);
                var latest = new DirectoryInfo(logsDir)
                    .EnumerateFiles("*.log")
                    .Where(f => !string.Equals(f.FullName, fullExclude, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();

                if (latest == null)
                {
                    return string.Empty;
                }

                using var fs = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var ring = new string[maxLines];
                int idx = 0;
                int total = 0;
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    ring[idx] = line;
                    idx = (idx + 1) % maxLines;
                    total++;
                }

                int count = Math.Min(total, maxLines);
                int start = total >= maxLines ? idx : 0;
                var sb = new StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    sb.AppendLine(ring[(start + i) % maxLines]);
                }
                return sb.ToString().TrimEnd();
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// Pure C# AArch64 (A64) interpreter implementing <see cref="ICpuEngine"/>.
    /// Executes guest code strictly from data memory using <c>SoftwarePageTable</c>
    /// with zero <c>PROT_EXEC</c>, <c>MAP_JIT</c>, <c>BreakpointJIT</c>, or dynamic code emit.
    /// </summary>
    public sealed class InterpreterEngine : ICpuEngine
    {
        private readonly ITickSource _tickSource;

        public InterpreterEngine(ITickSource tickSource)
        {
            _tickSource = tickSource;
        }

        /// <inheritdoc/>
        public ICpuContext CreateCpuContext(IMemoryManager memoryManager, bool for64Bit)
        {
            return new InterpreterCpuContext(_tickSource, memoryManager, for64Bit);
        }

        /// <summary>
        /// Overflow-safe unsigned absolute difference of two signed 64-bit integers
        /// (used by <c>SABD</c>/<c>SABA</c>/<c>SABDL</c>/<c>SABAL</c> without <c>Math.Abs</c> overflow).
        /// </summary>
        public static ulong SignedAbsDiff(long a, long b) => A64FpSimdExecutor.SignedAbsDiff(a, b);
    }
}
