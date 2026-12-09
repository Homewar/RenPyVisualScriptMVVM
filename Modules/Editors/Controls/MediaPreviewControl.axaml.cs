using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LibVLCSharp.Avalonia;
using LibVLCSharp.Shared;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;

namespace RenPyVisualScriptMVVM.Modules.Editors.Controls;

public partial class MediaPreviewControl : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private MediaPlayer? _player;
    private VideoView? _video;
    private string? _path;
    private bool _refreshing;
    private bool _volumePending;
    private volatile bool _decodeError;

    public MediaPreviewControl()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => RefreshControls();
    }

    public void EnableVideo()
    {
        _video = new VideoView();
        VideoSurface.Content = _video;
        VideoSurface.IsVisible = true;
    }

    public void SelectFile(string? path)
    {
        if (path == _path)
            return;

        ReleasePlayer();
        _path = path;
        TrackName.Text = path is null ? "Select an audio track" : Path.GetFileName(path);
        ToolTip.SetTip(TrackName, path);
        ShowError(null);
        RefreshControls();
    }

    public void TogglePlayback()
    {
        if (_path is null)
            return;

        try
        {
            if (_player?.State is VLCState.Playing or VLCState.Buffering)
                _player.SetPause(true);
            else
            {
                if (_player is null)
                    OpenPlayer(_path);
                _decodeError = false;
                ShowError(null);
                _volumePending = true;
                if (!_player!.Play())
                    throw new InvalidOperationException("The media could not be opened.");
                _clock.Start();
            }
            RefreshControls();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or TypeInitializationException
            or DllNotFoundException or BadImageFormatException or VLCException)
        {
            ReleasePlayer();
            ShowError(error is VLCException or DllNotFoundException or BadImageFormatException or TypeInitializationException
                ? "LibVLC could not start. The media playback engine is unavailable."
                : error.Message);
            RefreshControls();
        }
    }

    public void StopPlayback()
    {
        _player?.Stop();
        _clock.Stop();
        RefreshControls();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleasePlayer();
        RefreshControls();
        base.OnDetachedFromVisualTree(e);
    }

    private void OpenPlayer(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("The resource file could not be found.", path);

        var engine = MediaPreviewEngine.PlayerEngine;
        using var media = new Media(engine, Path.GetFullPath(path), FromType.FromPath);
        if (_video is null)
            media.AddOption(":no-video");

        _player = new MediaPlayer(engine) { EnableHardwareDecoding = false, Media = media };
        _player.EncounteredError += OnDecodeError;
        if (_video is not null)
            _video.MediaPlayer = _player;
    }

    private void ReleasePlayer()
    {
        _clock.Stop();
        if (_player is not null)
        {
            _player.EncounteredError -= OnDecodeError;
            _player.Stop();
            if (_video is not null)
                _video.MediaPlayer = null;
            _player.Dispose();
            _player = null;
        }
        _decodeError = false;
    }

    private void OnDecodeError(object? sender, EventArgs e) => _decodeError = true;

    private void ShowError(string? message)
    {
        PlaybackError.Text = message;
        PlaybackError.IsVisible = message is not null;
    }

    private void RefreshControls()
    {
        if (_decodeError)
        {
            ReleasePlayer();
            ShowError("Could not play this resource. The file may be damaged or use an unsupported codec.");
        }

        var state = _player?.State ?? VLCState.NothingSpecial;
        var playing = state is VLCState.Playing or VLCState.Buffering;
        var position = Math.Max(0, _player?.Time ?? 0);
        var length = Math.Max(0, _player?.Length ?? 0);
        if (_volumePending && state == VLCState.Playing)
        {
            _player!.Volume = (int)Volume.Value;
            _volumePending = false;
        }

        _refreshing = true;
        try
        {
            PlayButton.IsEnabled = _path is not null;
            PlayButton.Content = playing ? "Pause" : "Play";
            StopButton.IsEnabled = playing || state is VLCState.Paused or VLCState.Opening;
            Timeline.IsEnabled = length > 0 && _player?.IsSeekable == true;
            Timeline.Maximum = Math.Max(1, length);
            Timeline.Value = Math.Min(position, length);
            PlaybackTime.Text = $"{FormatTime(position)} / {FormatTime(length)}";
        }
        finally { _refreshing = false; }

        if (state is VLCState.Paused or VLCState.Stopped or VLCState.Ended or VLCState.Error)
            _clock.Stop();
    }

    private static string FormatTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private void Play_OnClick(object? sender, RoutedEventArgs e) => TogglePlayback();
    private void Stop_OnClick(object? sender, RoutedEventArgs e) => StopPlayback();

    private void Seek_OnValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_refreshing && _player?.IsSeekable == true)
            _player.Time = (long)e.NewValue;
    }

    private void Volume_OnValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_player is not null)
            _player.Volume = (int)e.NewValue;
    }
}
