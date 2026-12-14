using System;

namespace osu_replay_renderer_netcore.CustomHosts.Record;

internal static class VaapiSettings
{
    public static int Validate(EncoderConfig config)
    {
        if (config.Encoder is not ("h264_vaapi" or "hevc_vaapi"))
            throw new ArgumentException("Select h264_vaapi or hevc_vaapi as video_encoder");
        if (config.PixelFormat != PixelFormatMode.NV12)
            throw new ArgumentException("Set output_options.pixel_format to NV12");
        var size = config.Resolution;
        if (size.Width <= 0 || size.Height <= 0 || (size.Width | size.Height) % 2 != 0)
            throw new ArgumentException("NV12 requires positive even dimensions");
        if (config.FPS <= 0 || config.GopSize is <= 0)
            throw new ArgumentException("Frame rate and GOP size must be positive");
        if (config.RateControl is not (null or VideoRateControl.ConstantQuantizer)
            || !string.IsNullOrWhiteSpace(config.MaxBitrate) || !string.IsNullOrWhiteSpace(config.BufferSize))
            throw new ArgumentException("VA-API supports ConstantQuantizer without bitrate limits");
        double qp = config.Quality ?? 26;
        if (qp is < 1 or > 51 || qp != Math.Truncate(qp))
            throw new ArgumentException("VA-API video_quality must be an integer from 1 to 51");
        return (int)qp;
    }
}
