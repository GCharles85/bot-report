using System.Collections.Concurrent;

namespace BotReport.Api;

/// <summary>
/// Copies the console log to a file, one per day (e.g. data/logs/api-20261213.log), so problems can be
/// read after the fact. Turned on by Logging:File:Path (Development only by default). Uses the same
/// Logging:LogLevel filters as the console. Nothing secret is logged: the SearchApi key never is.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly string _prefix;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private StreamWriter? _writer;
    private string _openDay = "";

    /// <param name="path">A file path such as ../../data/logs/api.log; the date is added before the extension.</param>
    public FileLoggerProvider(string path)
    {
        _directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        _prefix = Path.GetFileNameWithoutExtension(path);
        Directory.CreateDirectory(_directory);
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string line)
    {
        lock (_gate)
        {
            var day = DateTime.Now.ToString("yyyyMMdd");
            if (_writer is null || day != _openDay)
            {
                _writer?.Dispose();
                var stream = new FileStream(Path.Combine(_directory, $"{_prefix}-{day}.log"),
                    FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(stream) { AutoFlush = true };
                _openDay = day;
            }
            _writer.WriteLine(line);
        }
    }

    public void Dispose()
    {
        lock (_gate) { _writer?.Dispose(); _writer = null; }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var level = logLevel switch
            {
                LogLevel.Trace => "TRC", LogLevel.Debug => "DBG", LogLevel.Information => "INF",
                LogLevel.Warning => "WRN", LogLevel.Error => "ERR", _ => "CRT",
            };
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {category}: {formatter(state, exception)}";
            if (exception is not null) line += Environment.NewLine + exception;
            provider.Write(line);
        }
    }
}
