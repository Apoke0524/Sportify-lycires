using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace SportifyLyrics
{
    internal sealed class LyricLine
    {
        public TimeSpan Time { get; private set; }
        public string Text { get; private set; }

        public LyricLine(TimeSpan time, string text)
        {
            Time = time;
            Text = text;
        }
    }

    internal sealed class LyricsSource
    {
        private static readonly Regex Timestamp = new Regex(
            @"\G\s*\[([0-9]{1,3}):([0-5]?[0-9])(?:[.:]([0-9]{1,3}))?\]",
            RegexOptions.CultureInvariant);
        private static readonly Regex Offset = new Regex(
            @"^\s*\[offset\s*:\s*([+-]?[0-9]+)\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex WordTimestamp = new Regex(@"<[0-9]{1,3}:[0-5]?[0-9](?:[.:][0-9]{1,3})?>");
        private static readonly Regex Whitespace = new Regex(@"\s+");
        private static readonly Regex Punctuation = new Regex(@"[^\p{L}\p{M}\p{Nd}]+");
        private static readonly HttpClient Client = CreateClient();

        private readonly SemaphoreSlim requestSlot = new SemaphoreSlim(1);
        private DateTimeOffset nextRequestAt = DateTimeOffset.MinValue;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SportifyLyrics/" +
                typeof(LyricsSource).Assembly.GetName().Version.ToString(2) + " (+https://github.com/Apoke0524/Sportify-lycires)");
            return client;
        }

        public async Task<IList<LyricLine>> GetAsync(string title, string artist, string album,
            TimeSpan duration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
                return new LyricLine[0];

            string query = "?track_name=" + Uri.EscapeDataString(title.Trim()) +
                "&artist_name=" + Uri.EscapeDataString(artist.Trim());
            string signature = query;
            if (!string.IsNullOrWhiteSpace(album))
                signature += "&album_name=" + Uri.EscapeDataString(album.Trim());
            double seconds = Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero);
            if (seconds >= 1 && seconds <= 3600)
                signature += "&duration=" + seconds.ToString(CultureInfo.InvariantCulture);

            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            string body = await RequestAsync("get" + signature, cancellationToken).ConfigureAwait(false);
            if (body != null)
            {
                var exact = json.Deserialize<Record>(body);
                if (Matches(exact, title, artist, album, duration))
                {
                    if (exact.instrumental)
                        return new LyricLine[0];
                    var lines = ParseLrc(exact.syncedLyrics);
                    if (lines.Count > 0)
                        return lines;
                }
            }

            // A compilation or reissue can have the same recording under a different album.
            body = await RequestAsync("search" + query, cancellationToken).ConfigureAwait(false);
            if (body != null)
            {
                var candidates = json.Deserialize<Record[]>(body) ?? new Record[0];
                foreach (var record in candidates.Where(r => Matches(r, title, artist, album, duration) && !r.instrumental)
                    .OrderByDescending(r => SameName(r.albumName, album))
                    .ThenBy(r => Math.Abs(r.duration - duration.TotalSeconds)))
                {
                    var lines = ParseLrc(record.syncedLyrics);
                    if (lines.Count > 0)
                        return lines;
                }
            }
            return new LyricLine[0];
        }

        private async Task<string> RequestAsync(string path, CancellationToken token)
        {
            await requestSlot.WaitAsync(token).ConfigureAwait(false);
            try
            {
                TimeSpan wait = nextRequestAt - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, token).ConfigureAwait(false);

                using (var response = await Client.GetAsync("https://lrclib.net/api/" + path, token).ConfigureAwait(false))
                {
                    nextRequestAt = DateTimeOffset.UtcNow.AddMilliseconds(250);
                    if ((int)response.StatusCode == 429 || response.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        var retry = response.Headers.RetryAfter;
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        nextRequestAt = retry == null ? now.AddSeconds(30) :
                            retry.Date ?? now.Add(retry.Delta ?? TimeSpan.FromSeconds(30));
                        nextRequestAt = nextRequestAt.AddMilliseconds(new Random().Next(50, 350));
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        return null;
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                requestSlot.Release();
            }
        }

        private sealed class Record
        {
            public string trackName { get; set; }
            public string artistName { get; set; }
            public string albumName { get; set; }
            public double duration { get; set; }
            public bool instrumental { get; set; }
            public string syncedLyrics { get; set; }
        }

        private static bool SameName(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;
            string a = Punctuation.Replace(first.Normalize(NormalizationForm.FormKC), "");
            string b = Punctuation.Replace(second.Normalize(NormalizationForm.FormKC), "");
            // Punctuation-only song titles need their original spelling to stay distinguishable.
            if (a.Length == 0 || b.Length == 0)
                return string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static bool Matches(Record record, string title, string artist, string album, TimeSpan duration)
        {
            if (record == null || !SameName(record.trackName, title) || !SameName(record.artistName, artist))
                return false;
            if (duration > TimeSpan.Zero && record.duration > 0)
                return Math.Abs(record.duration - duration.TotalSeconds) <= 2.5;
            return SameName(record.albumName, album);
        }

        public static IList<LyricLine> ParseLrc(string lrc)
        {
            var cues = new SortedDictionary<long, string>();
            int offset = 0;
            if (string.IsNullOrWhiteSpace(lrc))
                return new LyricLine[0];

            foreach (string line in lrc.TrimStart('\uFEFF').Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var offsetTag = Offset.Match(line);
                if (offsetTag.Success)
                {
                    int parsed;
                    if (int.TryParse(offsetTag.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                        offset = parsed;
                    continue;
                }
                var stamps = new List<long>();
                int end = 0;
                for (Match tag = Timestamp.Match(line); tag.Success; tag = tag.NextMatch())
                {
                    long minutes = long.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                    long seconds = long.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                    long fraction = long.Parse(tag.Groups[3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
                    stamps.Add((minutes * 60 + seconds) * 1000 + fraction);
                    end = tag.Index + tag.Length;
                }
                if (stamps.Count == 0)
                    continue;
                string words = Whitespace.Replace(WordTimestamp.Replace(line.Substring(end), ""), " ").Trim();
                foreach (long stamp in stamps)
                {
                    // Prefer the first written lyric if a translation shares its timestamp.
                    string existing;
                    if (!cues.TryGetValue(stamp, out existing) || existing.Length == 0)
                        cues[stamp] = words;
                }
            }

            if (!cues.Values.Any(value => value.Length > 0))
                return new LyricLine[0];
            var result = new List<LyricLine>();
            foreach (var cue in cues)
            {
                // A positive LRC offset advances the displayed lyrics.
                TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0L, cue.Key - offset));
                if (result.Count > 0 && result[result.Count - 1].Time == time)
                    result.RemoveAt(result.Count - 1);
                result.Add(new LyricLine(time, cue.Value));
            }
            return result;
        }
    }
}
