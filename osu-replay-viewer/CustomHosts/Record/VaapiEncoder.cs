using System;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using static FFmpeg.AutoGen.Abstractions.ffmpeg;

namespace osu_replay_renderer_netcore.CustomHosts.Record;

internal sealed class VaapiException(string message, Exception inner = null) : Exception(message, inner);

internal sealed unsafe class VaapiEncoder : EncoderBase, IOpenGLPlaneEncoder, IDisposable
{
    private const int queueCapacity = 4;
    private readonly VaapiRenderTargets targets = new();
    private readonly int qp;
    private readonly string device;
    private AVBufferRef* frames;
    private AVCodecContext* codec;
    private AVFormatContext* output;
    private AVStream* stream;
    private AVPacket* packet;
    private nint vaDisplay;
    private EncoderWorker<Submission> worker;
    private EncoderPacketPump pump;
    private long frameCount;
    private long packetCount;
    private bool finished;

    private readonly record struct Submission(nint Frame, VaapiRenderTargets.Fence Fence);

    public VaapiEncoder(EncoderConfig config) : base(config)
    {
        qp = VaapiSettings.Validate(config);
        device = Environment.GetEnvironmentVariable("VAAPI_DEVICE");
        if (string.IsNullOrWhiteSpace(device))
            device = "/dev/dri/renderD128";
    }

    public override bool CanWrite
    {
        get
        {
            worker?.ThrowIfFaulted();
            return worker != null && !finished;
        }
    }

    protected override void _startInternal()
    {
        if (worker != null || finished)
            throw new InvalidOperationException("VA-API encoder already started or disposed");

        // The GL producer also uses the pool, so free it only after joining the worker
        worker = new EncoderWorker<Submission>(queueCapacity, Initialize, Encode, Release, Flush, () => { });
        try
        {
            worker.Start();
        }
        catch (Exception error)
        {
            try { Finish(); } catch { }
            throw new VaapiException($"Failed to initialize {Config.Encoder} with FFmpeg 8: {error.Message}", error);
        }
    }

    private void Initialize()
    {
        FFmpegBindings.Initialize(Config.FFmpegPath);
        var encoder = avcodec_find_encoder_by_name(Config.Encoder);
        if (encoder == null)
            throw new NotSupportedException($"FFmpeg 8 encoder {Config.Encoder} is unavailable");

        AVBufferRef* deviceRef = null;
        Check(av_hwdevice_ctx_create(&deviceRef, AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI, device, null, 0),
            $"Cannot open VA-API device {device}");
        try
        {
            // AVVAAPIDeviceContext starts with the libva VADisplay
            vaDisplay = *(nint*)((AVHWDeviceContext*)deviceRef->data)->hwctx;
            frames = av_hwframe_ctx_alloc(deviceRef);
            if (frames == null) throw new OutOfMemoryException();
        }
        finally { av_buffer_unref(&deviceRef); }

        var pool = (AVHWFramesContext*)frames->data;
        pool->format = AVPixelFormat.AV_PIX_FMT_VAAPI;
        pool->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        pool->width = Config.Resolution.Width;
        pool->height = Config.Resolution.Height;
        // A fixed pool keeps imported DMA-BUFs valid across surface reuse and B-frame reordering
        pool->initial_pool_size = queueCapacity + 16;
        Check(av_hwframe_ctx_init(frames), "Cannot allocate VA-API NV12 surfaces");

        fixed (AVFormatContext** address = &output)
            Check(avformat_alloc_output_context2(address, null, null, Config.OutputPath), "Cannot select output format");
        stream = avformat_new_stream(output, null);
        codec = avcodec_alloc_context3(encoder);
        packet = av_packet_alloc();
        if (stream == null || codec == null || packet == null) throw new OutOfMemoryException();

        codec->hw_frames_ctx = av_buffer_ref(frames);
        if (codec->hw_frames_ctx == null) throw new OutOfMemoryException();
        codec->width = pool->width;
        codec->height = pool->height;
        codec->pix_fmt = pool->format;
        stream->time_base = codec->time_base = new AVRational { num = 1, den = Config.FPS };
        stream->avg_frame_rate = codec->framerate = new AVRational { num = Config.FPS, den = 1 };
        codec->color_range = AVColorRange.AVCOL_RANGE_JPEG;
        bool sd = Config.ColorSpace == ColorSpaceMode.BT601;
        codec->colorspace = sd ? AVColorSpace.AVCOL_SPC_BT470BG : AVColorSpace.AVCOL_SPC_BT709;
        codec->color_primaries = sd ? AVColorPrimaries.AVCOL_PRI_BT470BG : AVColorPrimaries.AVCOL_PRI_BT709;
        codec->color_trc = sd ? AVColorTransferCharacteristic.AVCOL_TRC_GAMMA22 : AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        if (Config.GopSize.HasValue) codec->gop_size = Config.GopSize.Value;
        if ((output->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            codec->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

        Check(av_opt_set(codec->priv_data, "rc_mode", "CQP", 0), "Cannot set VA-API rate control");
        Check(av_opt_set_int(codec->priv_data, "qp", qp, 0), "Cannot set VA-API quantizer");
        Check(avcodec_open2(codec, encoder, null), "Cannot start VA-API encoder");
        Check(avcodec_parameters_from_context(stream->codecpar, codec), "Cannot set video stream parameters");
        Check(avio_open(&output->pb, Config.OutputPath, AVIO_FLAG_WRITE), "Cannot open video output");
        Check(avformat_write_header(output, null), "Cannot write video header");

        pump = new EncoderPacketPump(frame => avcodec_send_frame(codec, (AVFrame*)frame),
            ReceivePackets, error => Check(error, "VA-API rejected a frame"), AVERROR(EAGAIN), AVERROR_EOF);
        Console.WriteLine($"[VA-API] {device} OpenGL -> DMA-BUF -> {Config.Encoder}, CQP {qp}");
    }

    public void WriteOpenGLPlanes(int sourceTexture, int shaderProgram)
    {
        worker.ThrowIfFaulted();
        AVFrame* frame = av_frame_alloc();
        if (frame == null) throw new OutOfMemoryException();
        VaapiRenderTargets.Fence fence = default;
        try
        {
            Check(av_hwframe_get_buffer(frames, frame, 0), "Cannot acquire a VA-API surface");
            frame->pts = frameCount;
            frame->duration = 1;
            fence = targets.Draw(vaDisplay, (uint)(nuint)frame->data[3], Config.Resolution, sourceTexture, shaderProgram);
            worker.Submit(new Submission((nint)frame, fence));
            frameCount++;
        }
        catch (Exception error)
        {
            fence.Dispose();
            av_frame_free(&frame);
            throw new VaapiException($"Cannot submit frame {frameCount}: {error.Message}", error);
        }
    }

    private void Encode(Submission item)
    {
        item.Fence.Wait();
        pump.Send(item.Frame);
    }

    private static void Release(Submission item)
    {
        item.Fence.Dispose();
        AVFrame* frame = (AVFrame*)item.Frame;
        av_frame_free(&frame);
    }

    private (int Count, int State) ReceivePackets()
    {
        int count = 0;
        while (true)
        {
            int state = avcodec_receive_packet(codec, packet);
            if (state < 0)
            {
                if (state != AVERROR(EAGAIN) && state != AVERROR_EOF)
                    Check(state, "Cannot receive VA-API packet");
                return (count, state);
            }

            packet->stream_index = stream->index;
            if (packet->duration == 0) packet->duration = 1;
            av_packet_rescale_ts(packet, codec->time_base, stream->time_base);
            Check(av_interleaved_write_frame(output, packet), "Cannot mux VA-API packet");
            packetCount++;
            count++;
        }
    }

    private void Flush()
    {
        pump.Send(0);
        if (frameCount != packetCount)
            throw new VaapiException($"Submitted {frameCount} frames but received {packetCount} packets");
        Check(av_write_trailer(output), "Cannot write video trailer");
        Check(avio_closep(&output->pb), "Cannot close video output");
        Console.WriteLine($"[VA-API] Encoded {packetCount} frames");
    }

    public void ReleaseOpenGLTargets() => targets.Dispose();

    protected override void _writeFrameInternal(ReadOnlySpan<byte> frame) =>
        throw new NotSupportedException("VA-API requires direct OpenGL rendering");

    protected override void _finishInternal()
    {
        if (finished) return;
        finished = true;
        try { worker?.Dispose(); }
        finally
        {
            if (packet != null) fixed (AVPacket** address = &packet) av_packet_free(address);
            if (codec != null) fixed (AVCodecContext** address = &codec) avcodec_free_context(address);
            if (frames != null) fixed (AVBufferRef** address = &frames) av_buffer_unref(address);
            if (output != null)
            {
                if (output->pb != null) avio_closep(&output->pb);
                avformat_free_context(output);
                output = null;
            }
        }
    }

    public void Dispose() => Finish();

    private static void Check(int status, string operation)
    {
        if (status >= 0) return;
        byte* message = stackalloc byte[256];
        av_strerror(status, message, 256);
        throw new VaapiException($"{operation}: {Marshal.PtrToStringUTF8((nint)message)} ({status})");
    }
}
