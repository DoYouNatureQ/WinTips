using System.Net.Http;
using System.Text.Json;

namespace WinTips.Core;

internal static class Contributors
{
    private const string ApiUrl = "https://api.github.com/repos/DoYouNatureQ/WinTips/contributors?per_page=100";

    private static readonly TimeSpan Throttle = TimeSpan.FromHours(24);

    private static int _busy;

    private static readonly HttpClient Http = CreateClient();

    public static List<string>? Cached { get; private set; }

    public static event Action? Changed;

    public static void StartBackgroundCheck(int delayMs = 30_000)
    {
        Cached = Parse(AppSettings.Instance.ContributorsCache);
        if (Cached.Count > 0) Changed?.Invoke();

        if (AppSettings.Instance.LastContributorsCheckAt is { } at && DateTime.UtcNow - at < Throttle) return;

        _ = Task.Run(async () =>
        {
            if (delayMs > 0) await Task.Delay(delayMs);
            await CheckAsync().ConfigureAwait(false);
        });
    }

    public static async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;

        try
        {
            using var resp = await Http.GetAsync(ApiUrl).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;

            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            var logins = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("login", out var login) || login.ValueKind != JsonValueKind.String) continue;
                string? name = login.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                logins.Add(name);
            }

            if (logins.Count == 0) return;

            var settings = AppSettings.Instance;
            settings.LastContributorsCheckAt = DateTime.UtcNow;
            settings.ContributorsCache = JsonSerializer.Serialize(logins);
            settings.Save();

            Cached = logins;
            Changed?.Invoke();
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static List<string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(json);
            if (list is null) return [];
            return list.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.TryParseAdd($"WinTips/{AppInfo.Version}");
        http.DefaultRequestHeaders.Accept.TryParseAdd("application/vnd.github+json");
        return http;
    }
}
