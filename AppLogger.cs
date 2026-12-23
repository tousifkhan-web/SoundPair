using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SoundPair;

/// <summary>
/// Thread-safe persistent file logger writing to soundpair.log next to the executable.
/// Captures application lifecycle events, audio pipeline diagnostics, and unhandled crashes
/// in both Debug and Release builds.
/// </summary>
internal static class AppLogger
{
    private static readonly object _lock = new();
    private static StreamWriter? _writer;
    private static FileTraceListener? _traceListener;
    private static bool _initialized;
    private static long _writtenBytes;
    private const long MaxLogBytes = 2 * 1024 * 1024; // 2 MB rotation threshold

    public static string LogFilePath { get; private set; } = string.Empty;

    public static void Initialize(string? baseDirectory = null)
    {
        lock (_lock)
        {
            if (_initialized) return;

            try
            {
                string exeDir = baseDirectory
                    ?? Path.GetDirectoryName(Environment.ProcessPath)
                    ?? AppContext.BaseDirectory;
                Directory.CreateDirectory(exeDir);
                LogFilePath = Path.Combine(exeDir, "soundpair.log");

                RotateIfNeededLocked(exeDir);
                OpenWriterLocked();

                if (_traceListener == null)
                {
                    _traceListener = new FileTraceListener();
                    Trace.Listeners.Add(_traceListener);
                }

                _initialized = true;
                Log($"=== SoundPair Started (v{typeof(AppLogger).Assembly.GetName().Version}, OS={Environment.OSVersion}) ===");
            }
            catch
            {
                // Never allow logging initialization failure to crash the app
            }
        }
    }

    private static void OpenWriterLocked()
    {
        long existingLen = 0;
        try
        {
            if (File.Exists(LogFilePath))
            {
                existingLen = new FileInfo(LogFilePath).Length;
            }
        }
        catch { }

        var stream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
        _writtenBytes = existingLen;
    }

    private static void RotateIfNeededLocked(string? exeDir = null)
    {
        try
        {
            if (string.IsNullOrEmpty(LogFilePath) || !File.Exists(LogFilePath)) return;
            var info = new FileInfo(LogFilePath);
            if (info.Length <= MaxLogBytes) return;

            string dir = exeDir ?? Path.GetDirectoryName(LogFilePath) ?? AppContext.BaseDirectory;
            string prevPath = Path.Combine(dir, "soundpair.prev.log");

            try
            {
                _writer?.Flush();
                _writer?.Dispose();
                _writer = null;
            }
            catch { _writer = null; }

            try
            {
                if (File.Exists(prevPath)) File.Delete(prevPath);
                File.Move(LogFilePath, prevPath);
                _writtenBytes = 0;
            }
            catch
            {
                // Rotation failed (e.g. previous log locked by external viewer); keep logging rather than aborting init
            }
        }
        catch { }
    }

    public static void Log(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";

        lock (_lock)
        {
            try
            {
                if (_writer == null) return;

                int approxBytes = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                if (_writtenBytes + approxBytes > MaxLogBytes)
                {
                    RotateIfNeededLocked();
                    if (_writer == null)
                    {
                        OpenWriterLocked();
                    }
                }

                _writer?.WriteLine(line);
                _writtenBytes += approxBytes;
            }
            catch { }
        }
    }

    public static void LogError(string context, Exception? ex)
    {
        if (ex == null)
        {
            Log($"[ERROR] {context}");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"[ERROR] {context}: {ex.GetType().FullName}: {ex.Message}");
        if (!string.IsNullOrEmpty(ex.StackTrace))
        {
            sb.AppendLine(ex.StackTrace);
        }

        var inner = ex.InnerException;
        int depth = 0;
        while (inner != null && depth < 5)
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  ---> Inner[{depth}]: {inner.GetType().FullName}: {inner.Message}");
            if (!string.IsNullOrEmpty(inner.StackTrace))
            {
                sb.AppendLine(inner.StackTrace);
            }
            inner = inner.InnerException;
            depth++;
        }

        Log(sb.ToString().TrimEnd());
    }

    public static void Shutdown()
    {
        lock (_lock)
        {
            try
            {
                if (_traceListener != null)
                {
                    _traceListener.FlushPending();
                    Trace.Listeners.Remove(_traceListener);
                    _traceListener.Dispose();
                    _traceListener = null;
                }
                _writer?.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] === SoundPair Exited Cleanly ===");
                _writer?.Flush();
                _writer?.Dispose();
                _writer = null;
            }
            catch { }
            finally
            {
                _initialized = false;
                _writtenBytes = 0;
            }
        }
    }

    private sealed class FileTraceListener : TraceListener
    {
        private readonly StringBuilder _lineBuffer = new();
        private readonly object _bufLock = new();

        public override void Write(string? message)
        {
            if (string.IsNullOrEmpty(message)) return;
            lock (_bufLock)
            {
                _lineBuffer.Append(message);
                FlushCompletedLinesLocked();
            }
        }

        public override void WriteLine(string? message)
        {
            lock (_bufLock)
            {
                if (!string.IsNullOrEmpty(message))
                {
                    _lineBuffer.Append(message);
                }
                string text = _lineBuffer.ToString().TrimEnd('\r', '\n');
                _lineBuffer.Clear();
                if (!string.IsNullOrEmpty(text))
                {
                    Log(text);
                }
            }
        }

        public void FlushPending()
        {
            lock (_bufLock)
            {
                if (_lineBuffer.Length > 0)
                {
                    string text = _lineBuffer.ToString().TrimEnd('\r', '\n');
                    _lineBuffer.Clear();
                    if (!string.IsNullOrEmpty(text))
                    {
                        Log(text);
                    }
                }
            }
        }

        private void FlushCompletedLinesLocked()
        {
            int idx;
            while ((idx = IndexOfNewLineLocked()) >= 0)
            {
                string line = _lineBuffer.ToString(0, idx).TrimEnd('\r');
                int removeLen = idx + 1;
                _lineBuffer.Remove(0, removeLen);
                if (!string.IsNullOrEmpty(line))
                {
                    Log(line);
                }
            }
        }

        private int IndexOfNewLineLocked()
        {
            for (int i = 0; i < _lineBuffer.Length; i++)
            {
                if (_lineBuffer[i] == '\n') return i;
            }
            return -1;
        }
    }
}
