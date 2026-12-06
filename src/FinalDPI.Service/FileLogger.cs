using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace FinalDPI.Service;

/// <summary>
/// Minimal rolling file logger (no extra packages): one file per day, <c>logs\service-yyyyMMdd.log</c>, at most
/// <see cref="MaxFileBytes"/> per file (further lines that day are dropped with one notice) and the newest
/// <see cref="FilesKept"/> files kept. Lines: <c>2026-12-06 14:35:01.123 INFO Category: message</c>. Thread-safe.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const int FilesKept = 7;
    public const long MaxFileBytes = 10L * 1024 * 1024;

    private readonly string _dir;
    private readonly TimeProvider _clock;
    private readonly LogLevel _minLevel;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private string? _currentPath;
    private bool _capNoted;

    public FileLoggerProvider(string logsDir, LogLevel minLevel = LogLevel.Information, TimeProvider? clock = null)
    {
        _dir = logsDir;
        _minLevel = minLevel;
        _clock = clock ?? TimeProvider.System;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortName(categoryName));

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    internal bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minLevel;

    internal void Write(LogLevel level, string category, string message, Exception? ex)
    {
        var now = _clock.GetLocalNow();
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ')
            .Append(Level(level)).Append(' ')
            .Append(category).Append(": ")
            .Append(message.ReplaceLineEndings(" | "));
        if (ex is not null)
        {
            line.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message.ReplaceLineEndings(" "));
        }

        lock (_gate)
        {
            try
            {
                var writer = WriterFor(now);
                if (writer.BaseStream.Length > MaxFileBytes)
                {
                    if (!_capNoted)
                    {
                        writer.WriteLine("(log size limit reached; further lines today are dropped)");
                        _capNoted = true;
                    }

                    return;
                }

                writer.WriteLine(line.ToString());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the service down.
            }
        }
    }

    private StreamWriter WriterFor(DateTimeOffset now)
    {
        var path = Path.Combine(_dir, "service-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        if (_writer is not null && path == _currentPath)
        {
            return _writer;
        }

        _writer?.Dispose();
        Directory.CreateDirectory(_dir);
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        _currentPath = path;
        _capNoted = false;
        Prune();
        return _writer;
    }

    private void Prune()
    {
        foreach (var old in Directory.EnumerateFiles(_dir, "service-*.log").OrderByDescending(f => f, StringComparer.Ordinal).Skip(FilesKept))
        {
            try
            {
                File.Delete(old);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRIT ",
        _ => "     ",
    };

    private static string ShortName(string category)
    {
        var dot = category.LastIndexOf('.');
        return dot >= 0 ? category[(dot + 1)..] : category;
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => owner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            owner.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
