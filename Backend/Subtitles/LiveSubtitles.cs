using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Serilog;
using Spana.Backend.App;
using Spana.Backend.Core;
using Spana.Backend.Player;

namespace Spana.Backend.Subtitles;

public sealed class SonioxException(string message) : Exception(message);

// Live subtitles from Soniox. VLC hands a 16 kHz mono copy of the stream's audio to smem, which goes to Soniox
// over a WebSocket. Words are held back until their audio has played, since VLC reads ahead of what is heard.
public static class LiveSubtitles
{
    private const string Model = "stt-rt-v6";
    private const string SocketUrl = "wss://stt-rt.soniox.com/transcribe-websocket";
    private const int SampleRate = 16000;
    private const double BytesPerMs = SampleRate * 2 / 1000.0;
    private const int IdleCloseMs = 10_000;
    private const int ClearAfterMs = 4500;
    // Sound reaches the speakers a little after VLC plays it out.
    private const int OutputLatencyMs = 400;
    private const int LeadSettleMs = 3000;
    private const int StallMs = 8000;
    private const int RestartCooldownMs = 120_000;

    public static readonly string[] Languages =
    [
        "af", "sq", "ar", "az", "eu", "be", "bn", "bs", "bg", "ca", "zh", "hr", "cs", "da", "nl", "en", "et", "fi", "fr",
        "gl", "de", "el", "gu", "he", "hi", "hu", "is", "id", "it", "ja", "kn", "kk", "ko", "lv", "lt", "mk", "ms", "ml",
        "mr", "no", "fa", "pl", "pt", "pa", "ro", "ru", "sr", "sk", "sl", "es", "su", "sw", "sv", "tl", "ta", "te", "th",
        "tr", "uk", "ur", "uz", "vi", "cy"
    ];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly Channel<Chunk> Audio = Channel.CreateBounded<Chunk>(
        new BoundedChannelOptions(4000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private static readonly object Gate = new();

    private readonly record struct Chunk(byte[] Data, int Generation);
    private readonly record struct Word(string Text, double At);

    private static int _generation;
    // Audio timeline of the current stream, in ms: how much reached us and how much has been heard.
    private static bool _anchored;
    private static double _receivedMs;
    private static double _heardMs;
    // VLC hands audio over this far ahead of playing it; measured once the start-up burst has passed.
    private static double? _leadMs;
    private static long _anchoredAt;
    private static long _lastAudioAt;
    private static long _restartedAt = -RestartCooldownMs;
    private static readonly List<Word> Finals = new();
    private static List<Word> _partial = new();
    private static string _text = "";
    // Characters of the running caption already dropped from its start, so the page can keep its lines in place.
    private static int _base;
    private static string? _error;
    // Stops reconnecting until the key or language changes.
    private static bool _blocked;
    private static int _formatWarned;

    private static unsafe byte* _buffer;
    private static nuint _bufferSize;

    public static bool Wanted =>
        SettingsService.Current.LiveSubtitlesOn && SettingsService.Current.LiveSubtitleLanguage.Length > 0 &&
        SettingsService.Current.SonioxKey.Length > 0;

    public static void Initialize()
    {
        _ = Task.Run(Worker);
        _ = Task.Run(Ticker);
    }

    public static unsafe string SoutOption()
    {
        long pre = (long)(delegate* unmanaged[Cdecl]<void*, byte**, nuint, void>)&Prerender;
        long post = (long)(delegate* unmanaged[Cdecl]<void*, byte*, uint, uint, uint, uint, nuint, long, void>)&Postrender;
        string tap = $"transcode{{acodec=s16l,channels=1,samplerate={SampleRate}}}:smem{{audio-prerender-callback={pre},audio-postrender-callback={post}}}";
        return $":sout=#duplicate{{dst=display,dst=\"{tap}\",select=audio}}";
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Prerender(void* data, byte** buffer, nuint size)
    {
        if (size > _bufferSize)
        {
            _buffer = (byte*)NativeMemory.Realloc(_buffer, size);
            _bufferSize = size;
        }
        *buffer = _buffer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Postrender(void* data, byte* buffer, uint channels, uint rate, uint samples, uint bits, nuint size, long pts)
    {
        try
        {
            if (channels != 1 || rate != SampleRate || bits != 16)
            {
                if (Interlocked.Exchange(ref _formatWarned, 1) == 0)
                    Log.Warning("Subtitle audio arrived as {Channels} ch {Rate} Hz {Bits} bit", channels, rate, bits);
                return;
            }
            Audio.Writer.TryWrite(new Chunk(new ReadOnlySpan<byte>(buffer, (int)size).ToArray(), Volatile.Read(ref _generation)));
        }
        catch
        {
        }
    }

    // A new stream, a seek or stop: the old audio and words no longer apply.
    private static readonly JsonSerializerOptions ConfigJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static void Reset()
    {
        // Looked up while the stream opens, so the first session already has the names.
        if (Wanted) _ = Task.Run(SubtitleTerms.ForNow);
        lock (Gate)
        {
            _generation++;
            _anchored = false;
            _receivedMs = 0;
            _heardMs = 0;
            _leadMs = null;
            Finals.Clear();
            _partial = new();
        }
        Publish("", _error);
    }

    // The key or language changed; the next audio opens a session with the new settings.
    public static void SettingsChanged()
    {
        _blocked = false;
        lock (Gate)
        {
            Finals.Clear();
            _partial = new();
        }
        Publish("", null);
    }

    public static async Task Verify(string key, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.soniox.com/v1/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var res = await Http.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SonioxException("Soniox did not accept this key.");
        if (!res.IsSuccessStatusCode) throw new SonioxException($"Soniox answered {(int)res.StatusCode}. Try again in a moment.");
    }

    private sealed class Session
    {
        public required ClientWebSocket Socket { get; init; }
        public required string Language { get; init; }
        public required int Generation { get; init; }
        public required double StartMs { get; init; }
        public double OriginalEndMs;
        public bool Shown;
        public string? Heard;
        public volatile bool Closed;
    }

    private static async Task Worker()
    {
        Session? session = null;
        long lastAudio = 0;
        long retryAt = 0;
        while (true)
        {
            try
            {
                bool ready;
                using (var wait = new CancellationTokenSource(1000))
                {
                    try { ready = await Audio.Reader.WaitToReadAsync(wait.Token); }
                    catch (OperationCanceledException) { ready = false; }
                }

                if (session != null && (session.Closed || session.Generation != _generation || !Wanted || _blocked ||
                    session.Language != SettingsService.Current.LiveSubtitleLanguage ||
                    Environment.TickCount64 - lastAudio > IdleCloseMs))
                {
                    End(session);
                    session = null;
                }
                if (!ready) continue;

                while (Audio.Reader.TryRead(out var chunk))
                {
                    double startMs;
                    lock (Gate)
                    {
                        if (chunk.Generation != _generation) continue;
                        if (!_anchored) _anchoredAt = Environment.TickCount64;
                        _anchored = true;
                        _lastAudioAt = Environment.TickCount64;
                        startMs = _receivedMs;
                        _receivedMs += chunk.Data.Length / BytesPerMs;
                    }
                    lastAudio = Environment.TickCount64;
                    string language = SettingsService.Current.LiveSubtitleLanguage;
                    if (!Wanted || _blocked) continue;

                    if (session is { } s && (s.Closed || s.Language != language || s.Generation != chunk.Generation))
                    {
                        End(s);
                        session = null;
                    }
                    if (session == null)
                    {
                        if (Environment.TickCount64 < retryAt) continue;
                        try
                        {
                            session = await Open(language, chunk.Generation, startMs);
                        }
                        catch (Exception ex)
                        {
                            retryAt = Environment.TickCount64 + 5000;
                            Log.Warning("Soniox connection failed: {Message}", ex.Message);
                            continue;
                        }
                    }
                    try
                    {
                        await session.Socket.SendAsync(chunk.Data, WebSocketMessageType.Binary, true, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug("Soniox send failed: {Message}", ex.Message);
                        session.Closed = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Live subtitle worker failed");
                await Task.Delay(1000);
            }
        }
    }

    private static async Task<Session> Open(string language, int generation, double startMs)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + SettingsService.Current.SonioxKey);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await socket.ConnectAsync(new Uri(SocketUrl), cts.Token);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            socket.Dispose();
            Block("Soniox did not accept the API key");
            throw new SonioxException("Key rejected");
        }
        // Favouring the viewer's languages keeps speech in them from being mistaken for a neighbour and translated.
        var hints = new[] { language, Iptv.Languages.Preferred }.Where(Languages.Contains).Distinct().ToArray();
        var terms = await SubtitleTerms.Current(TimeSpan.FromSeconds(2));
        var config = new
        {
            model = Model,
            audio_format = "pcm_s16le",
            sample_rate = SampleRate,
            num_channels = 1,
            enable_endpoint_detection = true,
            enable_language_identification = true,
            language_hints = hints,
            context = terms == null ? null : new
            {
                general = terms.General.Select(g => new { key = g.Key, value = g.Value }),
                terms = terms.Names
            },
            translation = new { type = "one_way", target_language = language }
        };
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(config, ConfigJson), WebSocketMessageType.Text, true, cts.Token);
        var session = new Session { Socket = socket, Language = language, Generation = generation, StartMs = startMs };
        _ = Task.Run(() => Receive(session));
        Log.Information("Live subtitles started in {Language}, hinting {Hints}", language, string.Join(",", hints));
        if (_error != null) Publish(_text, null);
        return session;
    }

    private static void End(Session session)
    {
        session.Closed = true;
        var socket = session.Socket;
        _ = Task.Run(async () =>
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(Array.Empty<byte>(), WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(3000);
            }
            catch
            {
            }
            socket.Abort();
            socket.Dispose();
        });
    }

    private static async Task Receive(Session session)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (session.Socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await session.Socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                using var doc = JsonDocument.Parse(message.ToArray());
                var root = doc.RootElement;
                if (root.TryGetProperty("error_code", out var code))
                {
                    OnError(code.GetInt32(), root.TryGetProperty("error_message", out var m) ? m.GetString() : null);
                    return;
                }
                if (root.TryGetProperty("tokens", out var tokens)) OnTokens(session, tokens);
                if (root.TryGetProperty("finished", out var finished) && finished.GetBoolean()) return;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Soniox response failed");
        }
        finally
        {
            session.Closed = true;
        }
    }

    private static void OnError(int code, string? message)
    {
        Log.Warning("Soniox error {Code}: {Message}", code, message);
        switch (code)
        {
            case 401 or 403:
                Block("Soniox did not accept the API key");
                break;
            case 402:
                Block("Your Soniox account is out of credit");
                break;
            case 408 or 413 or 429 or >= 500:
                break;
            default:
                Block(message is { Length: > 0 } ? "Soniox: " + message.TrimEnd('.') : $"Soniox error {code}");
                break;
        }
    }

    private static void Block(string error)
    {
        _blocked = true;
        Publish("", error);
    }

    private static void OnTokens(Session session, JsonElement tokens)
    {
        var finals = new List<Word>();
        var partial = new List<Word>();
        foreach (var t in tokens.EnumerateArray())
        {
            string text = t.GetProperty("text").GetString() ?? "";
            bool final = t.TryGetProperty("is_final", out var f) && f.GetBoolean();
            if (text is "<end>" or "<fin>") continue;
            string status = t.TryGetProperty("translation_status", out var st) ? st.GetString() ?? "none" : "none";
            double? start = t.TryGetProperty("start_ms", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : null;
            double? end = t.TryGetProperty("end_ms", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;
            if (end is { } endMs && status != "translation") session.OriginalEndMs = Math.Max(session.OriginalEndMs, endMs);
            if (final && status != "translation" && t.TryGetProperty("language", out var l) && l.GetString() is { Length: > 0 } heard && heard != session.Heard)
            {
                session.Heard = heard;
                Log.Debug("Soniox hears {Language}{Translating}", heard, heard == session.Language ? "" : ", translating");
            }
            // Spoken words in another language than the chosen one are only shown once translated.
            if (status == "original") continue;
            double at = session.StartMs + (status == "translation" ? session.OriginalEndMs : start ?? session.OriginalEndMs);
            (final ? finals : partial).Add(new Word(text, at));
        }
        lock (Gate)
        {
            if (session.Generation != _generation || session.Closed) return;
            // A new session starts its first word without a space.
            var first = finals.Count > 0 ? finals : partial;
            if (!session.Shown && Finals.Count > 0 && first.Count > 0 && !first[0].Text.StartsWith(' '))
                first[0] = first[0] with { Text = " " + first[0].Text };
            if (finals.Count > 0) session.Shown = true;
            Finals.AddRange(finals);
            _partial = partial;
        }
    }

    private static async Task Ticker()
    {
        var clock = Stopwatch.StartNew();
        double last = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                double now = clock.Elapsed.TotalMilliseconds;
                double dt = now - last;
                last = now;
                var state = PlayerService.GetState();
                string text;
                bool stalled;
                lock (Gate)
                {
                    if (!_anchored) continue;
                    long tick = Environment.TickCount64;
                    double heard = _heardMs;
                    if (state.Status != "paused") heard += dt * state.Rate;
                    if (_leadMs == null && tick - _anchoredAt > LeadSettleMs) _leadMs = _receivedMs - heard;
                    // The stream's clock drifts from ours, so steer toward the lead VLC keeps instead of trusting wall time.
                    if (_leadMs is { } lead) heard += (_receivedMs - lead - heard) * Math.Min(1, dt / 2000);
                    // Never backwards, or words already shown would vanish again.
                    _heardMs = Math.Max(_heardMs, Math.Min(heard, _receivedMs));
                    text = Visible(_heardMs - SettingsService.Current.AudioDelayMs - OutputLatencyMs);
                    if (state.Status != "playing") _lastAudioAt = tick;
                    stalled = tick - _lastAudioAt > StallMs && tick - _restartedAt > RestartCooldownMs;
                    if (stalled) _restartedAt = tick;
                }
                if (text != _text) Publish(text, _error);
                // The copied audio can stop when a stream changes its tracks mid-way; reopening brings it back.
                if (stalled && Wanted && !_blocked)
                {
                    Log.Warning("Subtitle audio stopped, reopening the stream");
                    PlayerService.Restart();
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Subtitle tick failed: {Message}", ex.Message);
            }
        }
    }

    // Everything heard since the caption last cleared; the page wraps it and shows the last two lines.
    private static string Visible(double heard)
    {
        while (Finals.Count > 0 && Finals[0].At < heard - 30_000) Drop(1);
        int shownFinals = 0;
        while (shownFinals < Finals.Count && Finals[shownFinals].At <= heard) shownFinals++;
        var words = Finals.Take(shownFinals).ToList();
        if (shownFinals == Finals.Count) words.AddRange(_partial.TakeWhile(w => w.At <= heard));
        if (words.Count == 0) return "";
        if (words[^1].At < heard - ClearAfterMs)
        {
            Drop(shownFinals);
            return "";
        }
        return string.Concat(words.Select(w => w.Text));
    }

    private static void Drop(int count)
    {
        for (int i = 0; i < count; i++) _base += Finals[i].Text.Length;
        Finals.RemoveRange(0, count);
    }

    private static void Publish(string text, string? error)
    {
        _text = text;
        _error = error;
        _ = MessageHub.Send("captions", GetState());
    }

    public static object GetState() => new { text = _text, @base = _base, error = _error };
}
