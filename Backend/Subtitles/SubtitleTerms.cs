using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Serilog;
using Spana.Backend.Core;
using Spana.Backend.Iptv;
using Spana.Backend.Player;

namespace Spana.Backend.Subtitles;

// The people and teams in the match on now, so Soniox spells players, coaches and clubs right.
internal static class SubtitleTerms
{
    internal sealed record Terms(string[] Names, (string Key, string Value)[] General);

    private const int MaxChars = 6000;
    private static readonly ConcurrentDictionary<string, (long At, Task<Terms?> Task)> Cache = new();
    private static readonly ConcurrentDictionary<string, (long At, List<ExternalMatch> List)> Fixtures = new();

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // A slow lookup only means the session starts without names.
    public static async Task<Terms?> Current(TimeSpan wait)
    {
        try
        {
            return await ForNow().WaitAsync(wait);
        }
        catch (Exception ex)
        {
            Log.Debug("Subtitle names unavailable: {Message}", ex.Message);
            return null;
        }
    }

    public static Task<Terms?> ForNow()
    {
        try
        {
            var item = PlayerService.GetState().Item;
            var account = SettingsService.ActiveAccount;
            if (item is not { Kind: MediaKind.Live } || account == null) return Task.FromResult<Terms?>(null);
            var channel = CatalogService.Find(account, MediaKind.Live, item.Id);
            long now = Now;
            if (channel?.EpgId is not { } epgId || GuideService.Get(account)?.Current(epgId, now) is not { } programme)
                return Task.FromResult<Terms?>(null);

            foreach (var (k, v) in Cache)
                if (now - v.At > 3_600_000) Cache.TryRemove(k, out _);
            string key = epgId + "|" + programme.Start;
            if (Cache.TryGetValue(key, out var hit) && now - hit.At < 10 * 60_000 && !hit.Task.IsFaulted) return hit.Task;
            var task = Build(account, channel, epgId, programme, now);
            Cache[key] = (now, task);
            return task;
        }
        catch (Exception ex)
        {
            return Task.FromException<Terms?>(ex);
        }
    }

    private static async Task<Terms?> Build(Account account, CatalogItem channel, string epgId, Programme p, long now)
    {
        var channels = SuggestionService.StreamsByEpg(account).GetValueOrDefault(epgId) ?? [channel];
        string title = SportService.ResolveTitle(p, channels);
        var look = SportService.Inspect(p, title, now);
        var parsed = look.Parsed;
        if (look.Skip || parsed.Teams.Count != 2) return null;

        var names = new List<string>();
        string? league = null, sport = look.Sport;
        if (MatchDataService.Enabled)
        {
            var context = MatchDataService.Context(parsed, title, p.Start);
            league = context.LeagueName;
            sport ??= context.Sport;
            var match = MatchDataService.ScoredMatch(parsed.Teams, p.Start) ?? await FromFixtures(context.League, parsed.Teams, p.Start);
            Log.Debug("Subtitle names for {Title}: league {League}, match {Match}", title, context.League, match);
            if (match is { } m) names.AddRange(await Lineup(m.Source, m.Id, m.League));
        }
        names.InsertRange(0, parsed.TeamNames);
        if (league != null) names.Insert(0, league);

        var kept = new List<string>();
        int chars = 0;
        foreach (var n in names.Select(n => n.Trim()).Where(n => n.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if ((chars += n.Length + 4) > MaxChars) break;
            kept.Add(n);
        }
        var general = new List<(string, string)> { ("domain", sport is null or "Other" or "Sport" ? "Sports" : sport) };
        general.Add(("topic", $"{parsed.TeamNames[0]} vs {parsed.TeamNames[1]}"));
        if (league != null) general.Add(("league", league));
        Log.Information("Live subtitles know {Count} names for {Title}", kept.Count, title);
        return new Terms(kept.ToArray(), general.ToArray());
    }

    // Football matches the scores do not list are looked up in their league's fixtures.
    private static async Task<(string, string, string?)?> FromFixtures(string? league, IReadOnlyList<ProgramTitle.TeamKey> teams, long start)
    {
        if (league is not { } l || !l.StartsWith("fm:", StringComparison.Ordinal)) return null;
        string id = l[3..];
        if (!Fixtures.TryGetValue(id, out var cached) || Now - cached.At > 3_600_000)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var body = await MatchDataService.GetBytes($"{SpanaApi.Base}/fixtures?league={Uri.EscapeDataString(id)}", cts.Token);
            cached = (Now, ParseFixtures(body));
            Fixtures[id] = cached;
        }
        return MatchDataService.FindIn(cached.List, teams, start) is { MatchId: { } match } ? ("fotmob", match, null) : null;
    }

    private static List<ExternalMatch> ParseFixtures(byte[] body)
    {
        var list = new List<ExternalMatch>();
        using var doc = JsonDocument.Parse(body);
        foreach (var m in (doc.RootElement.Prop("matches") ?? default).Items())
        {
            if (!DateTimeOffset.TryParse(m.Str("time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc)) continue;
            string hn = m.Prop("home")?.Str("name") ?? "", an = m.Prop("away")?.Str("name") ?? "";
            list.Add(new ExternalMatch
            {
                Source = "fotmob",
                MatchId = m.Str("id"),
                HomeName = hn,
                AwayName = an,
                Home = ProgramTitle.TeamKey.From(hn),
                Away = ProgramTitle.TeamKey.From(an),
                Start = utc.ToUnixTimeMilliseconds()
            });
        }
        return list;
    }

    // Team names first, then coaches, then players, so a long squad list is what gets cut.
    private static async Task<List<string>> Lineup(string source, string match, string? league)
    {
        string url = $"{SpanaApi.Base}/lineup?source={source}&match={Uri.EscapeDataString(match)}" +
            (league != null ? "&league=" + Uri.EscapeDataString(league) : "");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var body = await MatchDataService.GetBytes(url, cts.Token);
        using var doc = JsonDocument.Parse(body);
        var teams = (doc.RootElement.Prop("teams") ?? default).Items().ToList();
        var names = teams.Select(t => t.Str("name")).ToList();
        names.AddRange(teams.Select(t => t.Str("coach")));
        names.AddRange(teams.SelectMany(t => (t.Prop("players") ?? default).Items().Select(p => p.GetString())));
        return names.OfType<string>().ToList();
    }
}
