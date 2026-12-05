// The detection below is ported from jellyfin/jellyfin-plugin-trakt
// (https://github.com/jellyfin/jellyfin-plugin-trakt), master fee74847 with
// its open pull requests jellyfin/jellyfin-plugin-trakt#320, #321, #322, #323
// and #342 applied. My Library takes Trakt's values, so they map 1:1.
// Changed here: no result without a video stream, the file's own audio tracks
// before external audio files, Blu-ray folder (BDInfo) codec names, and the
// base layer's transfer when Jellyfin reports SDR. The ported code is under
// this license:
//
// The MIT License
//
// Copyright (c) Media Browser http://mediabrowser.tv
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WeTrakr.Sync;

/// <summary>
/// Media info of one Jellyfin copy, in My Library's values. Hdr null means no
/// HDR; any other null field is unknown (no width, no audio track, or no
/// accepted value fits it). Not a wire type: the push decides what to send for
/// a null (on an update My Library keeps a field that is left out, and empties
/// it on null).
/// </summary>
public class CopyMediaInfo
{
    public string? Resolution { get; set; }
    public string? Hdr { get; set; }
    public string? Audio { get; set; }
    public string? AudioChannels { get; set; }
    public bool Is3D { get; set; }
}

/// <summary>
/// Reads a movie's or episode's media info from its streams: the default video
/// stream for resolution and HDR, the main audio track for audio and channels,
/// and the item's 3D format. Each Jellyfin version of a title is its own item.
/// </summary>
public static class CopyMediaInfoReader
{
    // Height thresholds catch 4:3 and narrower or cropped videos; widths
    // catch scope films (1920x800 is 1080p). Below 576p everything is 480p,
    // the lowest resolution My Library takes.
    private const int MinHeight576P = 500;
    private const int MinHeight720P = 700;
    private const int MinHeight1080P = 1000;
    private const int MinHeight2160P = 2100;
    private const int MinWidth576P = 630;
    private const int MinWidth720P = 1200;
    private const int MinWidth1080P = 1400;
    private const int MinWidth2160P = 3800;

    // Words in the title of an audio track that isn't the programme audio.
    private static readonly string[] ExtraTrackTitles =
    {
        "commentary",
        "commentaire",
        "kommentar",
        "commento",
        "comentario",
        "descripti",
        "isolated",
        "music & effects",
        "music and effects"
    };

    /// <summary>
    /// Media info of an item; null when it has no video stream (not probed yet,
    /// or probing failed). Every call is one database query, so read only what is sent.
    /// </summary>
    public static CopyMediaInfo? Read(Video item)
        => Read(item.GetMediaStreams(), item.DefaultVideoStreamIndex, item.Is3D);

    /// <summary>Media info from a stream list; null when it has no video stream.</summary>
    public static CopyMediaInfo? Read(IReadOnlyList<MediaStream> streams, int? defaultVideoStreamIndex, bool is3D)
    {
        var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video && s.Index == defaultVideoStreamIndex)
            ?? streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video == null) return null;

        var info = new CopyMediaInfo
        {
            Resolution = Resolution(video),
            Hdr = Hdr(video),
            Is3D = is3D
        };

        var audio = BestAudioStream(streams);
        if (audio != null)
        {
            info.Audio = Audio(audio);
            info.AudioChannels = AudioChannels(audio);
        }

        return info;
    }

    /// <summary>
    /// The audio track that describes an item: its default track, skipping
    /// extras (commentaries, audio descriptions, isolated scores, no dialogue)
    /// and preferring the file's own tracks over external audio files. A
    /// lossless or Atmos/DTS:X track in the same language with at least as
    /// many channels replaces it, so a compatibility core next to a TrueHD or
    /// DTS-HD MA track isn't described. Only when the chosen track has no
    /// accepted codec or channels value does the best describable track win,
    /// same language first. On a tie, the first stream wins.
    /// </summary>
    public static MediaStream? BestAudioStream(IEnumerable<MediaStream> streams)
    {
        var audioStreams = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        var candidates = audioStreams.Where(s => !IsExtraTrack(s)).ToList();
        if (candidates.Count == 0) candidates = audioStreams;

        // External audio files come first in the stream list, ahead of the
        // file's own tracks, so when the file flags no default track (AVI,
        // M2TS) the first one would be an external file. Look in the file's
        // own tracks first. From 10.11 an external file is default only when
        // its name says so (movie.default.fre.ac3), which is the user's choice;
        // 10.10 also keeps the file's own default flag (.m4a, most .mka).
        var inFile = candidates.Where(s => !s.IsExternal).ToList();
        var pool = inFile.Count > 0 ? inFile : candidates;
#if JF1010
        var main = pool.FirstOrDefault(s => s.IsDefault) ?? pool.FirstOrDefault();
#else
        var main = candidates.FirstOrDefault(s => s.IsExternal && s.IsDefault)
            ?? pool.FirstOrDefault(s => s.IsDefault) ?? pool.FirstOrDefault();
#endif
        if (main == null) return null;

        var chosen = candidates
            .Where(s => s != main
                && IsSameLanguage(s, main)
                && (s.Channels ?? 0) >= (main.Channels ?? 0)
                && CanDescribe(s)
                && ((IsLossless(s) && !IsLossless(main)) || (IsSpatial(s) && !IsSpatial(main))))
            .OrderByDescending(IsSpatial)
            .ThenByDescending(IsLossless)
            .ThenByDescending(s => s.Channels ?? 0)
            .ThenByDescending(s => s.BitRate ?? 0)
            .FirstOrDefault() ?? main;
        if (CanDescribe(chosen)) return chosen;

        return candidates
            .Where(CanDescribe)
            .OrderByDescending(s => IsSameLanguage(s, main))
            .ThenByDescending(IsLossless)
            .ThenByDescending(IsSpatial)
            .ThenByDescending(s => s.Channels ?? 0)
            .ThenByDescending(s => s.BitRate ?? 0)
            .FirstOrDefault() ?? chosen;
    }

    /// <summary>Resolution of a video stream, by width or height.</summary>
    public static string? Resolution(MediaStream video)
    {
        if (!video.Width.HasValue) return null;

        var width = video.Width.Value;
        var height = video.Height ?? 0;
        if (width >= MinWidth2160P || height >= MinHeight2160P) return "uhd_4k";
        if (width >= MinWidth1080P || height >= MinHeight1080P) return video.IsInterlaced ? "hd_1080i" : "hd_1080p";
        if (width >= MinWidth720P || height >= MinHeight720P) return "hd_720p";
        if (width >= MinWidth576P && height >= MinHeight576P) return video.IsInterlaced ? "sd_576i" : "sd_576p";
        return video.IsInterlaced ? "sd_480i" : "sd_480p";
    }

    /// <summary>
    /// HDR format from Jellyfin's classification of a video stream; where
    /// Jellyfin reports SDR or invalid Dolby Vision, the base layer's transfer
    /// decides. Null for no HDR. Jellyfin 10.10 classifies Dolby Vision
    /// differently (profile 7 is HDR10, 8.6 and 10.6 are Dolby Vision, no
    /// HDR10+), and 12.0 rejects Dolby Vision whose colour metadata doesn't
    /// match, so a file can change value on an upgrade.
    /// </summary>
    public static string? Hdr(MediaStream video)
        => video.VideoRangeType switch
        {
#if JF1010
            VideoRangeType.DOVI
                or VideoRangeType.DOVIWithHDR10
                or VideoRangeType.DOVIWithHLG
                or VideoRangeType.DOVIWithSDR => "dolby_vision",
#else
            VideoRangeType.DOVI
                or VideoRangeType.DOVIWithHDR10
                or VideoRangeType.DOVIWithHDR10Plus
                or VideoRangeType.DOVIWithHLG
                or VideoRangeType.DOVIWithSDR
                or VideoRangeType.DOVIWithEL
                or VideoRangeType.DOVIWithELHDR10Plus => "dolby_vision",
            // Jellyfin ignores invalid Dolby Vision metadata, so describe the base layer instead.
            VideoRangeType.DOVIInvalid => BaseLayerHdr(video),
#endif
            VideoRangeType.HDR10Plus => "hdr10_plus",
            VideoRangeType.HDR10 => "hdr10",
            VideoRangeType.HLG => "hlg",
            // A Dolby Vision codec tag with an unknown profile (on 10.10 also an
            // out-of-spec profile 8 or 10) reads as SDR even on an HDR10 or HLG
            // base layer; real SDR has neither transfer.
            VideoRangeType.SDR => BaseLayerHdr(video),
            _ => null
        };

    private static string? BaseLayerHdr(MediaStream video)
    {
        if (string.Equals(video.ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase))
        {
#if JF1010
            return "hdr10";
#else
            return video.Hdr10PlusPresentFlag == true ? "hdr10_plus" : "hdr10";
#endif
        }

        if (string.Equals(video.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)) return "hlg";
        return null;
    }

    /// <summary>Codec of an audio stream as My Library names it; null when none fits.</summary>
    public static string? Audio(MediaStream audio)
    {
        // Blu-ray folders read with BDInfo (from 10.11 always, on 10.10 only
        // multi-clip playlists) name codecs MPEG-2 AAC, MPEG-4 AAC, AC3-EX, LPCM
        // and Atmos (TrueHD Atmos, with no profile so no spatial format), and
        // every DTS type is plain dts.
        var codec = string.IsNullOrEmpty(audio.Codec) ? null : audio.Codec.ToLowerInvariant().Replace(' ', '_');
        switch (codec)
        {
            case "aac":
            case "mpeg-2_aac":
            case "mpeg-4_aac":
                return "aac";
            case "ac3":
            case "ac3-ex":
                return "dolby_digital";
            case "dca":
            case "dts":
                return DtsAudio(audio);
            case "eac3":
                return audio.AudioSpatialFormat == AudioSpatialFormat.DolbyAtmos ? "dolby_digital_plus_atmos" : "dolby_digital_plus";
            case "flac":
                return "flac";
            case "mp2":
                return "mp2";
            case "mp3":
                return "mp3";
            case "ogg":
            case "vorbis":
                return "ogg";
            case "opus":
                return "ogg_opus";
            case "lpcm":
            case not null when codec.StartsWith("pcm_", StringComparison.Ordinal):
                return "lpcm";
            case "atmos":
                return "dolby_atmos";
            case "truehd":
                return audio.AudioSpatialFormat == AudioSpatialFormat.DolbyAtmos ? "dolby_atmos" : "dolby_truehd";
            case "wma":
            case "wmav2":
            case "wmapro":
            case "wmavoice":
                return "wma";
            default:
                return null;
        }
    }

    // DTS by its FFmpeg profile. DTS:X profiles are "DTS-HD MA + DTS:X" and
    // "DTS-HD MA + DTS:X IMAX", so check the spatial format first.
    private static string DtsAudio(MediaStream audio)
    {
        if (audio.AudioSpatialFormat == AudioSpatialFormat.DTSX) return "dts_x";

        var profile = audio.Profile ?? string.Empty;
        if (profile.Contains("DTS-HD MA", StringComparison.OrdinalIgnoreCase)) return "dts_ma";
        if (profile.Contains("DTS-HD HRA", StringComparison.OrdinalIgnoreCase)) return "dts_hr";
        return "dts";
    }

    /// <summary>Channels of an audio stream as My Library names them; null when none fits.</summary>
    public static string? AudioChannels(MediaStream audio)
    {
        switch (audio.ChannelLayout)
        {
            case "22.2":
            case "hexadecagonal":
                return "10.1";
            case "9.1.4":
                return "9.1";
            case "7.2.3":
            case "7.1.4":
                return "7.1.4";
            case "7.1.2":
                return "7.1.2";
            case "octagonal":
            case "7.1(wide-side)":
            case "7.1(wide)":
            case "7.1":
                return "7.1";
            case "7.0(front)":
            case "7.0":
            case "6.1(front)":
            case "6.1(back)":
            case "6.1":
                return "6.1";
            case "cube":
            case "5.1.4":
                return "5.1.4";
            case "5.1.2":
                return "5.1.2";
            case "hexagonal":
            case "6.0(front)":
            case "6.0":
            case "5.1(side)":
            case "5.1":
                return "5.1";
            case "5.0(side)":
            case "5.0":
                return "5.0";
            case "4.1":
                return "4.1";
            case "quad(side)":
            case "quad":
            case "4.0":
                return "4.0";
            case "3.1.2":
            case "3.1":
                return "3.1";
            case "3.0(back)":
            case "3.0":
                return "3.0";
            case "2.1":
                return "2.1";
            case "downmix":
            case "stereo":
                return "2.0";
            case "mono":
                return "1.0";
            default:
                // Missing or unknown layout, e.g. "6 channels": the most common layout for the count.
                return audio.Channels switch
                {
                    1 => "1.0",
                    2 => "2.0",
                    3 => "2.1",
                    4 => "4.0",
                    5 => "5.0",
                    6 => "5.1",
                    7 => "6.1",
                    8 => "7.1",
                    _ => null
                };
        }
    }

    private static bool IsExtraTrack(MediaStream audio)
        => string.Equals(audio.Language, "zxx", StringComparison.OrdinalIgnoreCase)
            || (audio.Title is not null && ExtraTrackTitles.Any(t => audio.Title.Contains(t, StringComparison.OrdinalIgnoreCase)));

    private static bool CanDescribe(MediaStream audio) => Audio(audio) != null && AudioChannels(audio) != null;

    private static bool IsSameLanguage(MediaStream first, MediaStream second)
        => string.Equals(first.Language, second.Language, StringComparison.OrdinalIgnoreCase);

    // BDInfo's TrueHD Atmos track is codec "Atmos" with no spatial format (see Audio).
    private static bool IsSpatial(MediaStream audio)
        => audio.AudioSpatialFormat != AudioSpatialFormat.None
            || string.Equals(audio.Codec, "atmos", StringComparison.OrdinalIgnoreCase);

    private static bool IsLossless(MediaStream audio)
    {
        var codec = audio.Codec?.ToLowerInvariant();
        return codec switch
        {
            "truehd" or "mlp" or "flac" or "alac" or "lpcm" or "atmos" => true,
            "dts" or "dca" => audio.Profile?.Contains("DTS-HD MA", StringComparison.OrdinalIgnoreCase) == true,
            _ => codec?.StartsWith("pcm_", StringComparison.Ordinal) == true
        };
    }
}
