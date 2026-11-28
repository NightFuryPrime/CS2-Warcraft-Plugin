using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace WarcraftPlugin.Diagnostics;

[Flags]
internal enum DebugCategory
{
    Models = 1,
    Abilities = 2,
    Functions = 4,
    Gameplay = 8,
    All = Models | Abilities | Functions | Gameplay
}

internal readonly record struct DebugOptions(DebugCategory Categories, int Seconds, int? Slot, string? Hero)
{
    internal static readonly DebugOptions Startup = new(DebugCategory.All, 60, null, null);

    internal static bool TryParse(IReadOnlyList<string> args, out DebugOptions options)
    {
        options = Startup;
        var categories = DebugCategory.All;
        var seconds = 60;
        int? slot = null;
        string? hero = null;
        var index = 0;
        if (index < args.Count && !args[index].Contains('=') && !int.TryParse(args[index], out _))
        {
            categories = 0;
            foreach (var name in args[index++].Split(','))
            {
                DebugCategory category = name.ToLowerInvariant() switch
                {
                    "models" => DebugCategory.Models,
                    "abilities" => DebugCategory.Abilities,
                    "functions" => DebugCategory.Functions,
                    "gameplay" => DebugCategory.Gameplay,
                    "all" => DebugCategory.All,
                    _ => 0
                };
                if (category == 0 || (category == DebugCategory.All && args[index - 1].Contains(',')) ||
                    (categories & category) != 0)
                    return false;
                categories |= category;
            }
        }
        if (index < args.Count && !args[index].Contains('=') && !int.TryParse(args[index++], out seconds))
            return false;
        if (seconds is < 10 or > 300)
            return false;

        for (; index < args.Count; index++)
        {
            var arg = args[index];
            if (arg.StartsWith("slot=", StringComparison.OrdinalIgnoreCase) && slot == null &&
                int.TryParse(arg.AsSpan(5), out var value) && value >= 0)
                slot = value;
            else if (arg.StartsWith("hero=", StringComparison.OrdinalIgnoreCase) && hero == null &&
                arg.Length is > 5 and <= 69 && arg[5..].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                hero = arg[5..].ToLowerInvariant();
            else
                return false;
        }
        options = new(categories, seconds, slot, hero);
        return true;
    }
}

// Entity serial is used for filtering and never written to the capture.
internal readonly record struct DebugActor(int Slot, uint Serial, string? Hero);

internal readonly record struct DebugDetails(
    int? Entity = null, string? EntityType = null, string? Asset = null, string? PreviousModel = null,
    string? ObservedModel = null, int? Ability = null, int? Target = null, float? Before = null,
    float? After = null, int? ArmorBefore = null, int? ArmorAfter = null,
    float? X = null, float? Y = null, float? Z = null, float? Amount = null);

internal readonly record struct DebugRecord(
    DateTimeOffset Utc, string Map, int Tick, DebugCategory Category, long OperationId,
    string Operation, string Outcome, string Reason, int? Slot, string? Hero, double? DurationMs,
    DebugDetails Details);

internal sealed class DebugCapture
{
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private DebugCaptureSession? _active;
    private DebugCaptureSession? _last;

    internal DebugCapture(string moduleDirectory, TimeProvider? clock = null)
    {
        _directory = Path.Combine(moduleDirectory, "logs");
        _clock = clock ?? TimeProvider.System;
    }

    internal DebugCaptureSession? Active => Volatile.Read(ref _active);

    internal bool Start(DebugOptions options, DebugActor? selected, out string message)
    {
        lock (_gate)
        {
            if (_active != null || _last is { Completion.IsCompleted: false })
            {
                message = "A debug capture is active or still flushing. Use wcdebug status.";
                return false;
            }
            if (options.Slot != selected?.Slot)
            {
                message = "The selected player is not connected.";
                return false;
            }

            var session = new DebugCaptureSession(_directory, options, selected, _clock);
            _last = session;
            Volatile.Write(ref _active, session);
            session.Start(reason => Stop(reason, session));
            message = session.Status(_clock.GetUtcNow());
            return true;
        }
    }

    internal string Status()
    {
        lock (_gate)
            return _last?.Status(_clock.GetUtcNow()) ?? "Warcraft debug capture is off.";
    }

    internal void StopForSlot(int slot)
    {
        var session = Active;
        if (session?.Options.Slot == slot)
            Stop("player_disconnected", session);
    }

    internal bool Stop(string reason, DebugCaptureSession? expected = null)
    {
        lock (_gate)
        {
            var session = _active;
            if (session == null || (expected != null && expected != session))
                return false;
            Volatile.Write(ref _active, null);
            session.Stop(reason, _clock.GetUtcNow());
            return true;
        }
    }
}

internal sealed class DebugCaptureSession
{
    private const int QueueCapacity = 1024;
    private const int RecordsPerSecond = 120;
    private const long FileLimit = 8 * 1024 * 1024;
    private const long RetentionLimit = 100 * 1024 * 1024;
    private const int SummaryReserve = 1024;
    private const string FilePattern = "warcraft-debug-*.jsonl";
    private static long _nextToken;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter<DebugCategory>(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly DebugActor? _selected;
    private readonly object _gate = new();
    private readonly Channel<DebugRecord> _queue;
    private readonly Dictionary<(DebugCategory, string, string, string, string?), int> _samples = [];
    private readonly DateTimeOffset _started;
    private readonly long _startTimestamp;
    private readonly string _id = Guid.NewGuid().ToString("N")[..12];
    private ITimer? _timer;
    private int _second = -1;
    private int _inSecond;
    private long _sequence;
    private long _written;
    private long _dropped;
    private bool _stopped;
    private DateTimeOffset _ended;
    private string _stopReason = string.Empty;
    private string? _writeError;

    internal DebugCaptureSession(string directory, DebugOptions options, DebugActor? selected, TimeProvider clock,
        int capacity = QueueCapacity)
    {
        _directory = directory;
        Options = options;
        _selected = selected;
        _clock = clock;
        _started = clock.GetUtcNow();
        _startTimestamp = clock.GetTimestamp();
        Pathname = Path.Combine(directory, $"warcraft-debug-{_started:yyyyMMddTHHmmssZ}-{_id}.jsonl");
        _queue = Channel.CreateBounded<DebugRecord>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    internal DebugOptions Options { get; }
    internal string Pathname { get; }
    internal long Token { get; } = Interlocked.Increment(ref _nextToken);
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal long NextId() => Interlocked.Increment(ref _sequence);
    internal bool Accepts(DebugActor? actor) =>
        (_selected == null || (actor?.Slot == _selected.Value.Slot && actor?.Serial == _selected.Value.Serial)) &&
        (Options.Hero == null || string.Equals(Options.Hero, actor?.Hero, StringComparison.OrdinalIgnoreCase));

    internal void Start(Action<string> stop)
    {
        lock (_gate)
        {
            if (!_stopped)
                _timer = _clock.CreateTimer(_ => stop("expired"), null, TimeSpan.FromSeconds(Options.Seconds),
                    Timeout.InfiniteTimeSpan);
        }
        Completion = Task.Run(() => WriteAsync(stop));
    }

    internal void Stop(string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            _stopped = true;
            _stopReason = reason;
            _ended = now;
            _timer?.Dispose();
            _queue.Writer.TryComplete();
        }
    }

    internal string Status(DateTimeOffset now)
    {
        lock (_gate)
        {
            var state = _stopped
                ? $"{(Completion.IsCompleted ? "stopped" : "flushing")} ({_stopReason})"
                : $"active, {Math.Max(0, Math.Ceiling((_started.AddSeconds(Options.Seconds) - now).TotalSeconds))}s remaining";
            return $"Warcraft debug {_id}: {state}; categories={Options.Categories}; slot={Options.Slot?.ToString() ?? "*"}; " +
                   $"hero={Options.Hero ?? "*"}; written={Interlocked.Read(ref _written)}; dropped={Interlocked.Read(ref _dropped)}; " +
                   $"file={Pathname}{(_writeError == null ? "" : $"; write error={_writeError}")}";
        }
    }

    internal void Record(in DebugRecord record)
    {
        if ((Options.Categories & record.Category) == 0)
            return;
        lock (_gate)
        {
            if (_stopped)
                return;
            var second = (int)_clock.GetElapsedTime(_startTimestamp).TotalSeconds;
            if (second >= Options.Seconds)
                return;
            if (_second != second)
            {
                _second = second;
                _inSecond = 0;
                _samples.Clear();
            }
            var key = (record.Category, record.Operation, record.Outcome, record.Reason, record.Details.Asset);
            _samples.TryGetValue(key, out var occurrences);
            if (_inSecond >= RecordsPerSecond || occurrences >= 4)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            _samples[key] = occurrences + 1;
            _inSecond++;
            if (!_queue.Writer.TryWrite(record))
                Interlocked.Increment(ref _dropped);
        }
    }

    private async Task WriteAsync(Action<string> stop)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            Prune(reserve: FileLimit);
            await using var file = new FileStream(Pathname, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                4096, FileOptions.Asynchronous);
            await WriteLine(file, new { kind = "header", schemaVersion = 1, captureId = _id, utc = _started,
                options = Options }).ConfigureAwait(false);
            await file.FlushAsync().ConfigureAwait(false);
            await foreach (var record in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
                if (file.Position + bytes.Length + 1 > FileLimit - SummaryReserve)
                {
                    Interlocked.Increment(ref _dropped);
                    stop("size_limit");
                    continue;
                }
                await file.WriteAsync(bytes).ConfigureAwait(false);
                await file.WriteAsync(Newline).ConfigureAwait(false);
                Interlocked.Increment(ref _written);
                if (!_queue.Reader.TryPeek(out _))
                    await file.FlushAsync().ConfigureAwait(false);
            }
            await WriteLine(file, new { kind = "summary", captureId = _id, utc = _ended, reason = _stopReason,
                written = Interlocked.Read(ref _written), dropped = Interlocked.Read(ref _dropped) }).ConfigureAwait(false);
            await file.FlushAsync().ConfigureAwait(false);
            Prune();
        }
        catch (Exception ex)
        {
            lock (_gate)
                _writeError = ex.GetType().Name;
            stop("write_error");
            while (_queue.Reader.TryRead(out _))
                Interlocked.Increment(ref _dropped);
            Console.Error.WriteLine($"[Warcraft] Debug capture {_id} could not write to its log ({ex.GetType().Name}).");
        }
    }

    private static readonly byte[] Newline = [(byte)'\n'];

    private static async Task WriteLine<T>(FileStream file, T value)
    {
        await file.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, Json)).ConfigureAwait(false);
        await file.WriteAsync(Newline).ConfigureAwait(false);
    }

    private void Prune(long reserve = 0)
    {
        var files = new DirectoryInfo(_directory).GetFiles(FilePattern)
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderBy(f => f.LastWriteTimeUtc).ToArray();
        var total = files.Sum(f => f.Length);
        var cutoff = _clock.GetUtcNow().UtcDateTime.AddDays(-7);
        foreach (var file in files)
        {
            if (file.FullName == Pathname || (file.LastWriteTimeUtc >= cutoff && total <= RetentionLimit - reserve))
                continue;
            var length = file.Length;
            file.Delete();
            total -= length;
        }
    }
}
