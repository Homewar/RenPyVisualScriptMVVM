using System;
using LibVLCSharp.Shared;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;

internal static class MediaPreviewEngine
{
    private static readonly Lazy<LibVLC> Playback = new(() =>
        Create("--no-video-title-show", "--no-sub-autodetect-file", "--no-metadata-network-access", "--avcodec-hw=none"));

    public static LibVLC PlayerEngine => Playback.Value;

    public static LibVLC Create(params string[] options)
    {
        LibVLCSharp.Shared.Core.Initialize();
        return new LibVLC(options);
    }
}
