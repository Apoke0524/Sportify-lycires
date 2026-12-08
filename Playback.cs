using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace SportifyLyrics
{
    internal sealed class PlaybackFrame
    {
        public string Title, Artist, Album;
        public TimeSpan Duration, Position;
        public bool IsPlaying, HasTimeline;
    }

    internal sealed class SpotifyPlayback
    {
        private GlobalSystemMediaTransportControlsSessionManager manager;
        private readonly PlaybackClock clock = new PlaybackClock();

        public async Task<PlaybackFrame> ReadAsync()
        {
            try
            {
                if (manager == null)
                    manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                        .AsTask().ConfigureAwait(false);

                var session = FindSpotify();
                if (session == null)
                {
                    clock.Reset();
                    return null;
                }

                var media = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
                if (media == null || String.IsNullOrWhiteSpace(media.Title))
                {
                    clock.Reset();
                    return null;
                }

                var playback = session.GetPlaybackInfo();
                var timeline = session.GetTimelineProperties();
                var frame = new PlaybackFrame {
                    Title = media.Title.Trim(),
                    Artist = (media.Artist ?? "").Trim(),
                    Album = (media.AlbumTitle ?? "").Trim(),
                    IsPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                };
                if (timeline != null)
                {
                    var track = String.Join("\n", session.SourceAppUserModelId, frame.Title, frame.Artist, frame.Album);
                    frame.Duration = timeline.EndTime - timeline.StartTime;
                    var raw = timeline.Position - timeline.StartTime;
                    frame.HasTimeline = clock.Update(track, raw, timeline.LastUpdatedTime, frame.Duration,
                        frame.IsPlaying, playback.PlaybackRate.GetValueOrDefault(1), DateTimeOffset.UtcNow,
                        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency, out frame.Position);
                    if (!frame.HasTimeline || frame.Duration < TimeSpan.Zero)
                        frame.Duration = TimeSpan.Zero;
                }
                return frame;
            }
            catch
            {
                // A closed session or restarted media service can invalidate the manager.
                manager = null;
                clock.Reset();
                throw;
            }
        }

        private GlobalSystemMediaTransportControlsSession FindSpotify()
        {
            GlobalSystemMediaTransportControlsSession paused = null;
            foreach (var session in manager.GetSessions())
            {
                if (!IsSpotifyId(session.SourceAppUserModelId))
                    continue;

                var status = session.GetPlaybackInfo().PlaybackStatus;
                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    return session;
                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
                    paused = session;
            }
            return paused;
        }

        internal static bool IsSpotifyId(string id)
        {
            return !String.IsNullOrEmpty(id) && (id.Equals("Spotify", StringComparison.OrdinalIgnoreCase)
                || id.Equals("Spotify.exe", StringComparison.OrdinalIgnoreCase)
                || id.EndsWith(@"\Spotify.exe", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("SpotifyAB.SpotifyMusic_", StringComparison.OrdinalIgnoreCase));
        }
    }

    // Windows timestamps identify the player's sample. A local monotonic clock advances
    // between samples and freezes immediately when the playback status changes.
    internal sealed class PlaybackClock
    {
        private string track;
        private TimeSpan samplePosition, sampleDuration;
        private DateTimeOffset sampleTime;
        private double position, lastRead, rate;
        private bool running, waitingForSample;

        public void Reset()
        {
            track = null;
            waitingForSample = false;
        }

        public bool Update(string newTrack, TimeSpan raw, DateTimeOffset stamp, TimeSpan duration,
            bool playing, double newRate, DateTimeOffset utcNow, double monotonicNow, out TimeSpan result)
        {
            bool sampleChanged = raw != samplePosition || stamp != sampleTime || duration != sampleDuration;
            bool trackChanged = newTrack != track;

            // Metadata and timeline changes arrive independently. Do not reuse the
            // end of the preceding song while Spotify publishes the next timeline.
            if (trackChanged)
                waitingForSample = track != null && !sampleChanged;
            if (sampleChanged)
                waitingForSample = false;

            bool usableStamp = stamp.Year >= 2000;
            bool available = !waitingForSample && (usableStamp || duration > TimeSpan.Zero || raw > TimeSpan.Zero);
            if (!available)
            {
                track = newTrack;
                samplePosition = raw;
                sampleTime = stamp;
                sampleDuration = duration;
                result = TimeSpan.Zero;
                return false;
            }

            if (newRate <= 0 || Double.IsNaN(newRate) || Double.IsInfinity(newRate))
                newRate = 1;
            if (sampleChanged || trackChanged)
            {
                position = raw.TotalSeconds;
                var age = (utcNow - stamp).TotalSeconds;
                var maxAge = duration > TimeSpan.Zero ? duration.TotalSeconds : TimeSpan.FromDays(1).TotalSeconds;
                if (playing && usableStamp && age > 0 && age <= maxAge)
                    position += age * newRate;
            }
            else if (running)
            {
                position += Math.Max(0, monotonicNow - lastRead) * rate;
            }

            position = Math.Max(0, position);
            if (duration > TimeSpan.Zero)
                position = Math.Min(position, duration.TotalSeconds);
            track = newTrack;
            samplePosition = raw;
            sampleTime = stamp;
            sampleDuration = duration;
            running = playing;
            rate = newRate;
            lastRead = monotonicNow;
            result = TimeSpan.FromSeconds(position);
            return true;
        }
    }
}
