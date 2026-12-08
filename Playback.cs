using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using SessionManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace SportifyLyrics
{
    internal sealed class PlaybackFrame
    {
        public string Title, Artist, Album;
        public TimeSpan Duration, Position;
        public bool IsPlaying, HasTimeline;
        public double Rate = 1;
    }

    internal sealed class SpotifyPlayback : IDisposable
    {
        private SessionManager manager;
        private readonly List<Session> candidates = new List<Session>();
        private Session selected;
        private readonly PlaybackClock clock = new PlaybackClock();
        private string title, artist, album, trackKey;
        private bool playing;
        private double rate;
        private long nextRepair;
        private int sessionsDirty = 1, playbackDirty = 1, mediaDirty = 1;
        private volatile bool disposed;

        // Windows can signal these events from any thread. The controller coalesces
        // them and serializes ReadAsync and Dispose on its dispatcher.
        public event EventHandler Changed;

        private void SessionsChanged(SessionManager sender, SessionsChangedEventArgs args)
        {
            Interlocked.Exchange(ref sessionsDirty, 1);
            NotifyChanged();
        }

        private void PlaybackChanged(Session sender, PlaybackInfoChangedEventArgs args)
        {
            Interlocked.Exchange(ref playbackDirty, 1);
            NotifyChanged();
        }

        private void MediaChanged(Session sender, MediaPropertiesChangedEventArgs args)
        {
            Interlocked.Exchange(ref mediaDirty, 1);
            NotifyChanged();
        }

        private void TimelineChanged(Session sender, TimelinePropertiesChangedEventArgs args)
        {
            NotifyChanged();
        }

        private void NotifyChanged()
        {
            var handler = Changed;
            if (!disposed && handler != null) handler(this, EventArgs.Empty);
        }

        public async Task<PlaybackFrame> ReadAsync()
        {
            try
            {
                if (disposed) return null;
                if (manager == null)
                {
                    var available = await SessionManager.RequestAsync().AsTask();
                    if (disposed) return null;
                    manager = available;
                    manager.SessionsChanged += SessionsChanged;
                }

                long now = Stopwatch.GetTimestamp();
                bool repair = now >= nextRepair;
                bool discover = Interlocked.Exchange(ref sessionsDirty, 0) != 0 || repair;
                bool readPlayback = Interlocked.Exchange(ref playbackDirty, 0) != 0 || discover;
                bool readMedia = Interlocked.Exchange(ref mediaDirty, 0) != 0 || repair;
                if (repair) nextRepair = now + 15 * Stopwatch.Frequency;
                if (discover) RefreshCandidates();
                if (readPlayback && SelectSession()) readMedia = true;
                if (selected == null) return null;

                if (readMedia)
                {
                    var media = await selected.TryGetMediaPropertiesAsync().AsTask();
                    if (disposed) return null;
                    title = media == null ? null : (media.Title ?? "").Trim();
                    artist = media == null ? "" : (media.Artist ?? "").Trim();
                    album = media == null ? "" : (media.AlbumTitle ?? "").Trim();
                    trackKey = String.Join("\n", title, artist, album);
                }
                if (String.IsNullOrEmpty(title))
                {
                    clock.Reset();
                    return null;
                }

                var timeline = selected.GetTimelineProperties();
                var frame = new PlaybackFrame {
                    Title = title, Artist = artist, Album = album, IsPlaying = playing, Rate = rate
                };
                if (timeline != null)
                {
                    frame.Duration = timeline.EndTime - timeline.StartTime;
                    var raw = timeline.Position - timeline.StartTime;
                    frame.HasTimeline = clock.Update(trackKey, raw, timeline.LastUpdatedTime, frame.Duration,
                        frame.IsPlaying, rate, DateTimeOffset.UtcNow,
                        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency, out frame.Position);
                    if (!frame.HasTimeline || frame.Duration < TimeSpan.Zero)
                        frame.Duration = TimeSpan.Zero;
                }
                return frame;
            }
            catch
            {
                // A closed session or restarted media service can invalidate the manager.
                Disconnect();
                throw;
            }
        }

        private void RefreshCandidates()
        {
            var live = new List<Session>();
            foreach (var session in manager.GetSessions())
            {
                if (!IsSpotifyId(session.SourceAppUserModelId)) continue;
                live.Add(session);
                if (!candidates.Contains(session))
                {
                    candidates.Add(session);
                    session.PlaybackInfoChanged += PlaybackChanged;
                }
            }
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                var old = candidates[i];
                if (live.Contains(old)) continue;
                TryUnsubscribe(delegate { old.PlaybackInfoChanged -= PlaybackChanged; });
                candidates.RemoveAt(i);
            }
        }

        private bool SelectSession()
        {
            Session choice = null;
            foreach (var candidate in candidates)
            {
                var info = candidate.GetPlaybackInfo();
                if (info == null || (info.PlaybackStatus != Status.Playing && info.PlaybackStatus != Status.Paused))
                    continue;
                choice = candidate;
                playing = info.PlaybackStatus == Status.Playing;
                rate = info.PlaybackRate.GetValueOrDefault(1);
                if (rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate)) rate = 1;
                if (playing) break;
            }
            if (selected == choice) return false;
            DetachSelected();
            selected = choice;
            if (selected != null)
            {
                selected.MediaPropertiesChanged += MediaChanged;
                selected.TimelinePropertiesChanged += TimelineChanged;
            }
            return true;
        }

        private void DetachSelected()
        {
            if (selected != null)
            {
                TryUnsubscribe(delegate { selected.TimelinePropertiesChanged -= TimelineChanged; });
                TryUnsubscribe(delegate { selected.MediaPropertiesChanged -= MediaChanged; });
            }
            selected = null;
            title = null;
            clock.Reset();
        }

        private void Disconnect()
        {
            DetachSelected();
            foreach (var session in candidates)
                TryUnsubscribe(delegate { session.PlaybackInfoChanged -= PlaybackChanged; });
            candidates.Clear();
            if (manager != null)
                TryUnsubscribe(delegate { manager.SessionsChanged -= SessionsChanged; });
            manager = null;
            nextRepair = 0;
        }

        private static void TryUnsubscribe(Action unsubscribe)
        {
            try { unsubscribe(); }
            // A media service restart can invalidate every outstanding event token.
            catch (COMException) { }
            catch (InvalidComObjectException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            disposed = true;
            Changed = null;
            Disconnect();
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
        private double restartObservedAt = double.NegativeInfinity;
        private bool running, waitingForSample;

        public void Reset()
        {
            track = null;
            waitingForSample = false;
            restartObservedAt = double.NegativeInfinity;
        }

        public bool Update(string newTrack, TimeSpan raw, DateTimeOffset stamp, TimeSpan duration,
            bool playing, double newRate, DateTimeOffset utcNow, double monotonicNow, out TimeSpan result)
        {
            bool sampleChanged = raw != samplePosition || stamp != sampleTime || duration != sampleDuration;
            bool trackChanged = newTrack != track;
            bool usableStamp = stamp.Year >= 2000;
            double elapsed = Math.Max(0, monotonicNow - lastRead);
            double projected = position + (running ? elapsed * rate : 0);
            bool nearStart = raw >= TimeSpan.Zero && raw.TotalSeconds <= 2;

            // Either notification can arrive first. Remember an observed change of length
            // or rewind to the start while the old title is still attached. Consume it
            // once when the corresponding metadata arrives, even if the timestamp is unchanged.
            bool adoptTimeline = track != null && trackChanged && !sampleChanged &&
                monotonicNow - restartObservedAt <= 15;
            if (trackChanged)
            {
                waitingForSample = track != null && !sampleChanged && !adoptTimeline;
                restartObservedAt = double.NegativeInfinity;
            }
            bool lengthChanged = sampleDuration > TimeSpan.Zero && duration > TimeSpan.Zero &&
                Math.Abs((duration - sampleDuration).TotalSeconds) > 1;
            bool rewoundToStart = nearStart && (projected - raw.TotalSeconds > 1 ||
                raw < samplePosition || (raw == TimeSpan.Zero && stamp > sampleTime));
            if (!trackChanged && !waitingForSample && sampleChanged && (lengthChanged || rewoundToStart))
                restartObservedAt = monotonicNow;
            // Attaching during a switch can yield the old title and a newly-started
            // timeline on the first read, before any earlier duration exists to compare.
            if (track == null && nearStart && usableStamp)
                restartObservedAt = monotonicNow - Math.Abs((utcNow - stamp).TotalSeconds);
            if (sampleChanged)
                waitingForSample = false;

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
            if (sampleChanged || (trackChanged && !adoptTimeline))
            {
                position = raw.TotalSeconds;
                var age = (utcNow - stamp).TotalSeconds;
                var maxAge = duration > TimeSpan.Zero ? duration.TotalSeconds : TimeSpan.FromDays(1).TotalSeconds;
                if (playing && usableStamp && age > 0 && age <= maxAge)
                    position += age * newRate;
            }
            else if (running)
            {
                position += elapsed * rate;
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
