using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;

namespace Reeled.Services;

public partial class LibVlcPlaybackService : ILibVlcPlaybackService
{
    private LibVLC? _libVLC;

    public string? EngineVersion => _engineVersion;
    private MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private DispatcherQueue? _dispatcherQueue;
    private string? _pendingFilePath;
    private long _pendingStartTimeMs;
    private readonly SemaphoreSlim _mediaLock = new(1, 1);
    private int _playGeneration;
    private string? _currentFilePath;
    private string[]? _currentSwapChainOptions;
    private bool _isDisposed;

    public event Action<float>? PositionChanged;
    public event Action<long>? TimeChanged;
    public event Action<long>? LengthChanged;
    public event Action? PlaybackStarted;
    public event Action? PlaybackPaused;
    public event Action? PlaybackStopped;
    public event Action? MediaEnded;
    public event Action? AudioTracksChanged;
    public event Action? SubtitlesChanged;

    public MediaPlayer? CurrentMediaPlayer => _mediaPlayer;
    public bool IsPlaying => _mediaPlayer?.IsPlaying ?? false;
    public float Position => _mediaPlayer?.Position ?? 0f;
    public long Time => _mediaPlayer?.Time ?? 0L;
    public long Length => _mediaPlayer?.Length ?? 0L;
    private int _storedVolume = 100;
    private bool _storedMute = false;
    private float _storedPlaybackRate = 1.0f;
    public int Volume => _storedVolume;
    public bool IsMuted => _mediaPlayer != null ? _mediaPlayer.Mute : _storedMute;
    public float PlaybackRate => _mediaPlayer != null ? _mediaPlayer.Rate : _storedPlaybackRate;
    public int CurrentAudioTrack => _mediaPlayer?.AudioTrack ?? -1;
    public float Fps => _mediaPlayer?.Fps ?? 0f;

    private readonly List<MediaPlayer> _secondaryAudioPlayers = new();
    private readonly List<Media> _secondaryMedias = new();
    private readonly Dictionary<int, MediaPlayer> _secondaryPlayersByTrack = new();
    private readonly List<int> _activeAudioTracks = new();
    private CancellationTokenSource? _secondaryAudioCts;
    private CancellationTokenSource? _playingSyncCts;
    private long _lastSecondarySyncTimestamp;

    public IReadOnlyList<int> ActiveAudioTracks
    {
        get
        {
            lock (_secondaryAudioPlayers)
            {
                return _activeAudioTracks.Count > 0 ? _activeAudioTracks.ToArray() : (CurrentAudioTrack >= 0 ? new[] { CurrentAudioTrack } : Array.Empty<int>());
            }
        }
    }

    public IReadOnlyList<Reeled.Models.AudioTrackInfo> GetAudioTracks()
    {
        var list = new List<Reeled.Models.AudioTrackInfo>();
        if (_mediaPlayer == null) return list;

        try
        {
            var descriptions = _mediaPlayer.AudioTrackDescription;
            int current = _mediaPlayer.AudioTrack;
            lock (_secondaryAudioPlayers)
            {
                if (descriptions != null)
                {
                    foreach (var desc in descriptions)
                    {
                        if (desc.Id == -1) continue; // Skip LibVLC internal "Disable" track as UI provides localized disable option
                        bool isSel = _activeAudioTracks.Count > 0 ? _activeAudioTracks.Contains(desc.Id) : (desc.Id == current);
                        list.Add(new Reeled.Models.AudioTrackInfo
                        {
                            Id = desc.Id,
                            Name = desc.Name,
                            IsSelected = isSel
                        });
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        return list;
    }

    public bool SetAudioTrack(int trackId)
    {
        return SetAudioTracks(trackId >= 0 ? new[] { trackId } : Array.Empty<int>());
    }

    public bool SetAudioTracks(IEnumerable<int> trackIds)
    {
        var validTracks = new List<int>();
        foreach (int t in trackIds)
        {
            if (t >= 0 && !validTracks.Contains(t))
            {
                validTracks.Add(t);
            }
        }

        lock (_secondaryAudioPlayers)
        {
            _activeAudioTracks.Clear();
            _activeAudioTracks.AddRange(validTracks);
        }

        if (validTracks.Count == 0)
        {
            StopSecondaryAudio();
            if (_mediaPlayer != null)
            {
                _mediaPlayer.SetAudioTrack(-1);
            }
            AudioTracksChanged?.Invoke();
            return true;
        }

        int primaryTrack = validTracks[0];
        bool success = false;
        if (_mediaPlayer != null)
        {
            success = _mediaPlayer.SetAudioTrack(primaryTrack);
        }

        var secondaryTracks = new List<int>();
        for (int i = 1; i < validTracks.Count; i++)
        {
            secondaryTracks.Add(validTracks[i]);
        }
        SyncSecondaryAudioTracks(secondaryTracks);

        AudioTracksChanged?.Invoke();
        return success;
    }

    private void StopSecondaryAudio()
    {
        lock (_secondaryAudioPlayers)
        {
            if (_secondaryAudioCts != null)
            {
                try
                {
                    _secondaryAudioCts.Cancel();
                    _secondaryAudioCts.Dispose();
                }
                catch { }
                _secondaryAudioCts = null;
            }

            foreach (var p in _secondaryAudioPlayers)
            {
                try
                {
                    p.Stop();
                    p.Dispose();
                }
                catch { }
            }
            _secondaryAudioPlayers.Clear();
            foreach (var m in _secondaryMedias)
            {
                try { m.Dispose(); } catch { }
            }
            _secondaryMedias.Clear();
            _secondaryPlayersByTrack.Clear();
        }
    }

    private void SyncSecondaryAudioTracks(List<int> secondaryTracks)
    {
        StopSecondaryAudio();
        if (_libVLC == null || string.IsNullOrWhiteSpace(_currentFilePath) || secondaryTracks.Count == 0)
            return;

        string filePath = _currentFilePath;
        lock (_secondaryAudioPlayers)
        {
            var cts = new CancellationTokenSource();
            _secondaryAudioCts = cts;
            var token = cts.Token;

            foreach (int trackId in secondaryTracks)
            {
                try
                {
                    var slavePlayer = new MediaPlayer(_libVLC);
                    var media = new Media(_libVLC, filePath, FromType.FromPath);
                    media.AddOption(":no-video");
                    media.AddOption(":no-spu");
                    media.AddOption(":no-sub-autodetect-file");
                    media.AddOption(":file-caching=150");
                    media.AddOption($":audio-track-id={trackId}");
                    _secondaryMedias.Add(media);
                    slavePlayer.Media = media;
                    slavePlayer.Volume = _storedVolume;
                    slavePlayer.Mute = IsMuted;
                    slavePlayer.SetRate(PlaybackRate);
                    if (_eqBands != null || _audioDelayMs != 0)
                    {
                        // Mixed-in tracks get the same EQ and sync as the main one
                        slavePlayer.Playing += (s2, e2) => Dispatch(() =>
                        {
                            if (_audioDelayMs != 0) { try { slavePlayer.SetAudioDelay(_audioDelayMs * 1000L); } catch { } }
                            if (_eqBands != null) ApplyEqualizer();
                        });
                    }
                    _secondaryPlayersByTrack[trackId] = slavePlayer;

                    int targetTrack = trackId;
                    slavePlayer.Playing += (s, e) =>
                    {
                        if (token.IsCancellationRequested) return;
                        Dispatch(() =>
                        {
                            try
                            {
                                if (token.IsCancellationRequested) return;
                                slavePlayer.SetAudioTrack(targetTrack);
                                slavePlayer.Volume = _storedVolume;
                                if (_mediaPlayer != null)
                                {
                                    long t = _mediaPlayer.Time;
                                    if (t > 0 && Math.Abs(slavePlayer.Time - t) > 150)
                                    {
                                        slavePlayer.Time = t;
                                    }
                                    if (!_mediaPlayer.IsPlaying)
                                    {
                                        slavePlayer.Pause();
                                    }
                                }
                            }
                            catch { }
                        });
                    };

                    slavePlayer.Play();

                    Task.Run(async () =>
                    {
                        for (int r = 0; r < 5; r++)
                        {
                            if (token.IsCancellationRequested) break;
                            try
                            {
                                await Task.Delay(100, token);
                            }
                            catch
                            {
                                break;
                            }
                            if (token.IsCancellationRequested) break;

                            try
                            {
                                if (token.IsCancellationRequested) break;
                                if (slavePlayer.AudioTrack != targetTrack)
                                {
                                    slavePlayer.SetAudioTrack(targetTrack);
                                }
                                if (_mediaPlayer != null)
                                {
                                    long t = _mediaPlayer.Time;
                                    if (t > 0 && Math.Abs(slavePlayer.Time - t) > 200)
                                    {
                                        slavePlayer.Time = t;
                                    }
                                    if (!_mediaPlayer.IsPlaying && slavePlayer.IsPlaying)
                                    {
                                        slavePlayer.Pause();
                                    }
                                }
                            }
                            catch { }
                        }
                    }, token);

                    _secondaryAudioPlayers.Add(slavePlayer);
                }
                catch (Exception ex)
                {
                    Helpers.Log.Error("SecondaryAudio Error", ex);
                }
            }
        }
    }

    public int CurrentSubtitleTrack => _mediaPlayer?.Spu ?? -1;

    public IReadOnlyList<Reeled.Models.SubtitleTrackInfo> GetSubtitleTracks()
    {
        var list = new List<Reeled.Models.SubtitleTrackInfo>();
        if (_mediaPlayer == null) return list;

        try
        {
            var descriptions = _mediaPlayer.SpuDescription;
            int current = _mediaPlayer.Spu;
            if (descriptions != null)
            {
                foreach (var desc in descriptions)
                {
                    if (desc.Id == -1) continue; // Skip LibVLC internal "Disable" track as UI provides localized disable option
                    list.Add(new Reeled.Models.SubtitleTrackInfo
                    {
                        Id = desc.Id,
                        Name = desc.Name,
                        IsSelected = desc.Id == current
                    });
                }
            }
        }
        catch (Exception)
        {
        }

        return list;
    }

    public bool SetSubtitleTrack(int trackId)
    {
        if (_mediaPlayer == null) return false;
        try
        {
            bool success = _mediaPlayer.SetSpu(trackId);
            SubtitlesChanged?.Invoke();
            return success;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool AddSubtitleFile(string filePath)
    {
        if (_mediaPlayer == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            string uri = new Uri(filePath).AbsoluteUri;
            bool success = _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, uri, select: true);
            if (success && !_externalSubtitles.Contains(uri)) _externalSubtitles.Add(uri);
            SubtitlesChanged?.Invoke();
            return success;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void SetSubtitleDelay(long delayMs)
    {
        if (_mediaPlayer == null) return;
        try
        {
            _subtitleDelayMs = delayMs;
            _mediaPlayer.SetSpuDelay(delayMs * 1000L);
        }
        catch { }
    }

    private static bool _coreInitialized;
    private static readonly object _coreLock = new();

    private static void EnsureCoreInitialized()
    {
        if (_coreInitialized) return;
        lock (_coreLock)
        {
            if (_coreInitialized) return;
            try
            {
                string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
                string libvlcDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "libvlc", $"win-{arch}");
                if (Directory.Exists(libvlcDir))
                {
                    Core.Initialize(libvlcDir);
                }
                else
                {
                    Core.Initialize();
                }
                _coreInitialized = true;
            }
            catch (Exception ex)
            {
                Helpers.Log.Error("Core.Initialize Error", ex);
            }
        }
    }

    // Holds libvlc's plugin bank loaded until the real engine exists. The bank is refcounted, so
    // without a live instance every new LibVLC rescans the plugins folder.
    private LibVLC? _warmLibVLC;
    private readonly Task _warmTask;
    private string? _engineVersion;
    private int _engineGeneration;

    public LibVlcPlaybackService()
    {
        _dispatcherQueue = App.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        _warmTask = Task.Run(WarmUp);
    }

    /// <summary>
    /// Loads libvlc in the background so the first clip doesn't pay for it. The packaged libvlc has no
    /// plugins.dat, so without one every launch LoadLibrary's all ~320 plugin DLLs to read their
    /// descriptors; the first run after install (or update) writes the cache next to the plugins.
    /// </summary>
    private void WarmUp()
    {
        EnsureCoreInitialized();
        try
        {
            var options = new List<string> { "--no-audio", "--no-video", "--no-osd", "--no-sub-autodetect", "--no-lua", "--no-stats" };
            bool rebuildCache = PluginCacheIsStale(out string? marker);
            if (rebuildCache) options.Add("--reset-plugins-cache");
            _warmLibVLC = new LibVLC(options.ToArray());
            _engineVersion = _warmLibVLC.Version;
            if (rebuildCache && marker != null)
            {
                try { File.WriteAllText(marker, CacheStamp()); } catch { }
            }
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("LibVLC Prewarm Error", ex);
        }
    }

    private static string PluginsDirectory()
    {
        string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "libvlc", $"win-{arch}", "plugins");
    }

    private static string CacheStamp() =>
        typeof(LibVlcPlaybackService).Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>
    /// True when plugins.dat is missing or was written for another build. libvlc only discards cache
    /// entries whose DLL changed, it never rewrites the file, so an update would otherwise leave every
    /// launch scanning again.
    /// </summary>
    private static bool PluginCacheIsStale(out string? marker)
    {
        marker = null;
        try
        {
            string dir = PluginsDirectory();
            if (!Directory.Exists(dir)) return false;
            marker = Path.Combine(dir, "plugins.reeled");
            return !File.Exists(Path.Combine(dir, "plugins.dat")) ||
                   !File.Exists(marker) ||
                   File.ReadAllText(marker).Trim() != CacheStamp();
        }
        catch
        {
            return false;
        }
    }

    private static (LibVLC, MediaPlayer) CreateEngine(string[] swapChainOptions, IEnumerable<string> subtitleOptions)
    {
        EnsureCoreInitialized();

        LibVLC libVlc;
        try
        {
            var options = new List<string>
            {
                "--no-osd",
                "--no-video-title-show",
                "--no-mouse-events",
                "--no-sub-autodetect",
                "--no-lua",
                "--no-stats",
                "--no-snapshot-preview",
                "--avcodec-hw=any",
                "--avcodec-fast",
                "--file-caching=150",
                "--live-caching=150",
                "--disc-caching=150",
                "--network-caching=150"
            };

            options.AddRange(swapChainOptions);
            // Subtitles built into a video use the saved style; libvlc reads it once, at start
            options.AddRange(subtitleOptions);

            libVlc = new LibVLC(enableDebugLogs: false, options.ToArray());
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("InitializeEngine Error", ex);
            libVlc = new LibVLC(
                "--no-osd",
                "--no-sub-autodetect",
                "--no-lua",
                "--no-stats",
                "--avcodec-hw=any",
                "--avcodec-fast",
                "--file-caching=150"
            );
        }

        var player = new MediaPlayer(libVlc)
        {
            EnableMouseInput = false,
            EnableKeyInput = false
        };
        return (libVlc, player);
    }

    /// <summary>
    /// Builds the engine for the video view's swap chain on a worker thread (libvlc startup can take a
    /// while on a cold disk) and plays whatever was requested in the meantime.
    /// </summary>
    public async Task AttachToVideoViewAsync(LibVLCSharp.Platforms.Windows.VideoView videoView, string[] swapChainOptions)
    {
        _dispatcherQueue ??= App.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

        if (_libVLC == null || _currentSwapChainOptions == null || !AreOptionsEqual(_currentSwapChainOptions, swapChainOptions))
        {
            int generation = ++_engineGeneration;
            CancelPlayingSync();
            StopSecondaryAudio();
            var oldPlayer = _mediaPlayer;
            var oldLibVlc = _libVLC;
            _libVLC = null;
            _mediaPlayer = null;
            _currentSwapChainOptions = (string[])swapChainOptions.Clone();
            var options = _currentSwapChainOptions;
            var subtitleOptions = SubtitleStyleEngineOptions(App.GetService<ILocalStorageService>().CurrentSettings.PlayerSession?.Subtitles).ToArray();

            var (libVlc, player) = await Task.Run(async () =>
            {
                try { oldPlayer?.Dispose(); } catch { }
                try { oldLibVlc?.Dispose(); } catch { }
                await _warmTask.ConfigureAwait(false);
                return CreateEngine(options, subtitleOptions);
            });

            if (generation != _engineGeneration || _isDisposed)
            {
                // A newer swap chain arrived while this one was starting
                _ = Task.Run(() =>
                {
                    try { player.Dispose(); } catch { }
                    try { libVlc.Dispose(); } catch { }
                });
                return;
            }

            _libVLC = libVlc;
            _mediaPlayer = player;
            _engineVersion = libVlc.Version;
            RegisterPlayerEvents(player);

            // The real instance now holds the plugin bank
            var warm = _warmLibVLC;
            _warmLibVLC = null;
            if (warm != null) _ = Task.Run(() => { try { warm.Dispose(); } catch { } });
        }

        if (_mediaPlayer != null)
        {
            if (!ReferenceEquals(videoView.MediaPlayer, _mediaPlayer))
            {
                videoView.MediaPlayer = _mediaPlayer;
            }

            // Volume, mute and speed chosen while the engine was starting
            ApplyAllVolumes();
            _mediaPlayer.Mute = _storedMute;
            _mediaPlayer.SetRate(_storedPlaybackRate);

            if (!string.IsNullOrEmpty(_pendingFilePath))
            {
                string path = _pendingFilePath;
                long startMs = _pendingStartTimeMs;
                _pendingFilePath = null;
                _ = PlayMediaAsync(path, startMs);
            }
        }
    }

    public void DisposeEngine()
    {
        try
        {
            Stop();
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("DisposeEngine Error", ex);
        }
    }

    private static bool AreOptionsEqual(string[] a, string[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private CancellationToken ResetPlayingSync()
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _playingSyncCts, next);
        if (prev != null)
        {
            try { prev.Cancel(); prev.Dispose(); } catch { }
        }
        return next.Token;
    }

    private void CancelPlayingSync()
    {
        var prev = Interlocked.Exchange(ref _playingSyncCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); prev.Dispose(); } catch { }
        }
    }

    private void RegisterPlayerEvents(MediaPlayer player)
    {
        player.PositionChanged += (s, e) => Dispatch(() => { if (!_isDisposed && ReferenceEquals(_mediaPlayer, player)) PositionChanged?.Invoke(e.Position); });
        player.TimeChanged += (s, e) => Dispatch(() =>
        {
            if (_isDisposed || !ReferenceEquals(_mediaPlayer, player)) return;
            if (_storedPlaybackRate > 0.1f && Math.Abs(player.Rate - _storedPlaybackRate) > 0.05f)
            {
                player.SetRate(_storedPlaybackRate);
            }
            lock (_secondaryAudioPlayers)
            {
                long now = Environment.TickCount64;
                if (now - _lastSecondarySyncTimestamp > 3000)
                {
                    foreach (var p in _secondaryAudioPlayers)
                    {
                        if (p.IsPlaying && Math.Abs(p.Time - e.Time) > 1500)
                        {
                            _lastSecondarySyncTimestamp = now;
                            p.Time = e.Time;
                            break;
                        }
                    }
                }
            }
            TimeChanged?.Invoke(e.Time);
        });
        player.LengthChanged += (s, e) => Dispatch(() => { if (!_isDisposed && ReferenceEquals(_mediaPlayer, player)) LengthChanged?.Invoke(e.Length); });
        player.Playing += (s, e) => Dispatch(() =>
        {
            if (_isDisposed || !ReferenceEquals(_mediaPlayer, player)) return;
            ReapplySessionEffects();
            ApplyAllVolumes();
            player.Mute = _storedMute;
            if (_storedPlaybackRate > 0.1f)
            {
                player.SetRate(_storedPlaybackRate);
            }
            PlaybackStarted?.Invoke();
            AudioTracksChanged?.Invoke();
            SubtitlesChanged?.Invoke();

            var token = ResetPlayingSync();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                    Dispatch(() =>
                    {
                        if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(_mediaPlayer, player) || !player.IsPlaying) return;
                        ApplyAllVolumes();
                        player.Mute = _storedMute;
                        if (_storedPlaybackRate > 0.1f) player.SetRate(_storedPlaybackRate);
                    });

                    await Task.Delay(200, token).ConfigureAwait(false);
                    Dispatch(() =>
                    {
                        if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(_mediaPlayer, player)) return;
                        if (player.IsPlaying && _storedPlaybackRate > 0.1f && Math.Abs(player.Rate - _storedPlaybackRate) > 0.05f)
                            player.SetRate(_storedPlaybackRate);
                        AudioTracksChanged?.Invoke();
                        SubtitlesChanged?.Invoke();
                    });

                    await Task.Delay(450, token).ConfigureAwait(false);
                    Dispatch(() =>
                    {
                        if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(_mediaPlayer, player)) return;
                        AudioTracksChanged?.Invoke();
                        SubtitlesChanged?.Invoke();
                    });

                    await Task.Delay(600, token).ConfigureAwait(false);
                    Dispatch(() =>
                    {
                        if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(_mediaPlayer, player)) return;
                        AudioTracksChanged?.Invoke();
                        SubtitlesChanged?.Invoke();
                    });
                }
                catch (OperationCanceledException) { }
            }, token);
        });
        player.Paused += (s, e) => Dispatch(() => { if (!_isDisposed && ReferenceEquals(_mediaPlayer, player)) PlaybackPaused?.Invoke(); });
        player.Stopped += (s, e) => Dispatch(() => { if (!_isDisposed && ReferenceEquals(_mediaPlayer, player)) PlaybackStopped?.Invoke(); });
        player.EndReached += (s, e) => Dispatch(() => { if (!_isDisposed && ReferenceEquals(_mediaPlayer, player)) MediaEnded?.Invoke(); });
    }

    private void Dispatch(Action action)
    {
        var dispatcher = _dispatcherQueue ?? App.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        if (dispatcher != null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() => action());
        }
        else
        {
            action();
        }
    }

    public async Task PlayMediaAsync(string filePath, long startTimeMs = 0)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return;

        int generation = Interlocked.Increment(ref _playGeneration);

        CancelPlayingSync();
        StopSecondaryAudio();
        lock (_secondaryAudioPlayers)
        {
            _activeAudioTracks.Clear();
        }

        _currentFilePath = filePath;

        if (_libVLC == null || _mediaPlayer == null || _currentSwapChainOptions == null)
        {
            _pendingFilePath = filePath;
            _pendingStartTimeMs = startTimeMs;
            return;
        }

        // Serialize media swaps: rapid next/previous presses must not stop and dispose media concurrently
        await _mediaLock.WaitAsync();
        try
        {
            // A newer request arrived while waiting; let it win
            if (generation != Volatile.Read(ref _playGeneration)) return;

            var player = _mediaPlayer;
            var libVlc = _libVLC;
            await Task.Run(() =>
            {
                try
                {
                    if (player.IsPlaying || player.State == VLCState.Playing || player.State == VLCState.Paused)
                    {
                        player.Stop();
                    }

                    var oldMedia = _currentMedia;
                    _currentMedia = null;
                    if (oldMedia != null)
                    {
                        try { oldMedia.Dispose(); } catch { }
                    }

                    var newMedia = new Media(libVlc, filePath, FromType.FromPath);
                    newMedia.AddOption(":no-sub-autodetect-file");
                    if (!App.GetService<ILocalStorageService>().CurrentSettings.HardwareDecoding)
                    {
                        newMedia.AddOption(":avcodec-hw=none");
                    }
                    newMedia.AddOption(":file-caching=150");
                    // Reopening the same clip (e.g. to apply a subtitle style) keeps subtitle files the user added
                    if (!string.Equals(_externalSubtitlesFor, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _externalSubtitles.Clear();
                        _externalSubtitlesFor = filePath;
                    }
                    foreach (var sub in _externalSubtitles)
                    {
                        try { newMedia.AddSlave(MediaSlaveType.Subtitle, 4, sub); } catch { }
                    }
                    if (startTimeMs > 0)
                    {
                        newMedia.AddOption(FormattableString.Invariant($":start-time={startTimeMs / 1000.0:0.###}"));
                    }
                    _currentMedia = newMedia;
                    player.Play(newMedia);
                }
                catch (Exception ex)
                {
                    Helpers.Log.Error("PlayMediaAsync Error", ex);
                }
            });
        }
        finally
        {
            _mediaLock.Release();
        }
    }

    public async Task StopAsync()
    {
        _pendingFilePath = null;
        Interlocked.Increment(ref _playGeneration);
        CancelPlayingSync();
        StopSecondaryAudio();

        var player = _mediaPlayer;
        if (player == null) return;

        // MediaPlayer.Stop blocks while the video output tears down; keep it off the UI thread
        await _mediaLock.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                try { player.Stop(); }
                catch (Exception ex) { Helpers.Log.Error("StopAsync Error", ex); }
            });
        }
        finally
        {
            _mediaLock.Release();
        }
    }

    public void NextFrame()
    {
        if (_mediaPlayer == null) return;
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.SetPause(true);
            }
        }
        _mediaPlayer.NextFrame();
    }

    public void Play()
    {
        _mediaPlayer?.Play();
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Play();
            }
        }
    }

    public void Pause()
    {
        _mediaPlayer?.SetPause(true);
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.SetPause(true);
            }
        }
    }

    public void TogglePlayPause()
    {
        if (_mediaPlayer == null) return;
        if (_mediaPlayer.IsPlaying)
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    public void Stop()
    {
        _pendingFilePath = null;
        Interlocked.Increment(ref _playGeneration);
        CancelPlayingSync();
        StopSecondaryAudio();
        try
        {
            _mediaPlayer?.Stop();
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("Stop Error", ex);
        }
    }

    public void SetPosition(float ratio)
    {
        if (_mediaPlayer == null) return;
        ratio = Math.Clamp(ratio, 0.0f, 1.0f);
        _mediaPlayer.Position = ratio;
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Position = ratio;
            }
        }
        long estimatedTime = (long)(ratio * (_mediaPlayer.Length > 0 ? _mediaPlayer.Length : 0));
        Dispatch(() =>
        {
            PositionChanged?.Invoke(ratio);
            TimeChanged?.Invoke(estimatedTime);
        });
    }

    public void SeekTime(long timeMs)
    {
        if (_mediaPlayer == null) return;
        _mediaPlayer.Time = Math.Max(0, timeMs);
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Time = Math.Max(0, timeMs);
            }
        }
        float pos = _mediaPlayer.Length > 0 ? (float)timeMs / _mediaPlayer.Length : 0f;
        Dispatch(() =>
        {
            TimeChanged?.Invoke(timeMs);
            PositionChanged?.Invoke(pos);
        });
    }

    public void SkipSeconds(int seconds)
    {
        if (_mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        long targetTime = _mediaPlayer.Time + (seconds * 1000L);
        targetTime = Math.Clamp(targetTime, 0L, _mediaPlayer.Length);
        _mediaPlayer.Time = targetTime;
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Time = targetTime;
            }
        }
        float pos = (float)targetTime / _mediaPlayer.Length;
        Dispatch(() =>
        {
            TimeChanged?.Invoke(targetTime);
            PositionChanged?.Invoke(pos);
        });
    }

    private void ApplyAllVolumes()
    {
        if (_mediaPlayer != null)
        {
            _mediaPlayer.Volume = _storedVolume;
        }
        lock (_secondaryAudioPlayers)
        {
            foreach (var kvp in _secondaryPlayersByTrack)
            {
                kvp.Value.Volume = _storedVolume;
            }
        }
    }

    public void SetVolume(int volume)
    {
        _storedVolume = Math.Clamp(volume, 0, 300);
        ApplyAllVolumes();
    }

    public void SetMute(bool isMuted)
    {
        _storedMute = isMuted;
        if (_mediaPlayer != null)
        {
            _mediaPlayer.Mute = _storedMute;
        }
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Mute = _storedMute;
            }
        }
    }

    public void ToggleMute()
    {
        _storedMute = !_storedMute;
        if (_mediaPlayer != null)
        {
            _mediaPlayer.Mute = _storedMute;
        }
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.Mute = _storedMute;
            }
        }
    }

    public void SetPlaybackRate(float rate)
    {
        _storedPlaybackRate = Math.Clamp(rate, 0.25f, 4.0f);
        if (_mediaPlayer != null)
        {
            int res = _mediaPlayer.SetRate(_storedPlaybackRate);
            if (res != 0)
            {
                Task.Run(async () =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        await Task.Delay(100);
                        if (_mediaPlayer != null && (_mediaPlayer.IsPlaying || _mediaPlayer.State == VLCState.Playing || _mediaPlayer.State == VLCState.Paused))
                        {
                            if (_mediaPlayer.SetRate(_storedPlaybackRate) == 0)
                                break;
                        }
                    }
                });
            }
        }
        lock (_secondaryAudioPlayers)
        {
            foreach (var p in _secondaryAudioPlayers)
            {
                p.SetRate(_storedPlaybackRate);
            }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Interlocked.Increment(ref _playGeneration);
        CancelPlayingSync();
        StopSecondaryAudio();

        bool locked = false;
        try
        {
            locked = _mediaLock.Wait(TimeSpan.FromSeconds(1));
        }
        catch { }

        try
        {
            var player = Interlocked.Exchange(ref _mediaPlayer, null);
            var media = Interlocked.Exchange(ref _currentMedia, null);
            var libVlc = Interlocked.Exchange(ref _libVLC, null);
            var warm = Interlocked.Exchange(ref _warmLibVLC, null);

            try { player?.Stop(); } catch { }
            try { player?.Dispose(); } catch { }
            try { media?.Dispose(); } catch { }
            try { libVlc?.Dispose(); } catch { }
            try { warm?.Dispose(); } catch { }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (locked)
            {
                try { _mediaLock.Release(); } catch { }
            }
        }
    }
}
