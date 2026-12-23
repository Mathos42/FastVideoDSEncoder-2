using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Gericom.FastVideoDS.Frames;
using static FFmpeg.AutoGen.ffmpeg;

namespace Gericom.FastVideoDSEncoder
{
    public unsafe class FFMpegDecoder : IDisposable
    {
        public const int StreamAuto = -1;
        public const int NoStream   = -2;

        private const int TargetAudioRate = 47605;

        private AVFormatContext* _formatContext;
        private AVCodecContext*  _videoDecContext;
        private AVCodecContext*  _audioDecContext;
        private SwsContext*      _swsContext;
        private SwrContext*      _swrContext;
        private AVPacket*        _packet;
        private AVFrame*         _frame;

        private byte* _rgbData;
        private byte* _rotData;
        private int   _videoScaledWidth;
        private int   _videoXOffset;
        private int   _swsWidth;
        private int   _swsHeight;
        private int   _rotationDegrees; // CCW: 0, 90, 180, 270
        private bool  _eofFlushed;
        private bool  _disposed;

        // Destination pointer/stride for sws_scale never change after
        // construction, so build them once here instead of allocating a
        // fresh byte*[]/int[] on every frame.
        private byte_ptrArray4 _dstData;
        private int_array4     _dstLinesize;

        private readonly Queue<RefFrame> _frameQueue = new();
        private readonly FramePool       _framePool;
        private          short[]         _leftBuffer  = new short[2 * 48000];
        private          short[]         _rightBuffer = new short[2 * 48000];
        private          int             _audioSampleCount;
        private          int             _audioReadOffset;
        private          int             _audioWriteOffset;

        private bool _hasVideoPts;
        private bool _hasAudioPts;
        private long _curVideoPts;
        private long _curAudioPts;

        public long FirstVideoPts    { get; private set; } = AV_NOPTS_VALUE;
        public long FirstAudioPktPos { get; private set; } = -1;

        public long MaxAudioPktPos { get; set; } = -1;

        public int VideoStreamId { get; }
        public int AudioStreamId { get; }

        public int FrameHeight { get; private set; }

        static FFMpegDecoder()
        {
            ffmpeg.RootPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "x64");
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_FATAL);
        }

        public FFMpegDecoder(string srcPath, long startPts = 0, int videoStreamId = -1, int audioStreamId = -1)
        {
            try
            {
                AVFormatContext* formatContext = null;
                int openRet = avformat_open_input(&formatContext, srcPath, null, null);
                if (openRet < 0)
                    throw new Exception($"avformat_open_input error: {GetAvError(openRet)}");

                _formatContext = formatContext;

                int infoRet = avformat_find_stream_info(_formatContext, null);
                if (infoRet < 0)
                    throw new Exception($"avformat_find_stream_info error: {GetAvError(infoRet)}");

                if (videoStreamId >= 0 &&
                    (videoStreamId >= _formatContext->nb_streams ||
                     _formatContext->streams[videoStreamId]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO))
                    throw new ArgumentException(nameof(videoStreamId));

                if (audioStreamId >= 0 &&
                    (audioStreamId >= _formatContext->nb_streams ||
                     _formatContext->streams[audioStreamId]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO))
                    throw new ArgumentException(nameof(audioStreamId));

                for (int i = 0; i < _formatContext->nb_streams; i++)
                {
                    var codecType = _formatContext->streams[i]->codecpar->codec_type;

                    if (videoStreamId != NoStream && videoStreamId < 0 && codecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    {
                        videoStreamId = i;
                        continue;
                    }

                    if (audioStreamId != NoStream && audioStreamId < 0 && codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                    {
                        audioStreamId = i;
                        continue;
                    }
                }

                if (videoStreamId != NoStream && videoStreamId < 0)
                    throw new Exception("No video stream found");

                // Unlike video, a missing audio track is not an error - fall back to NoStream.
                if (audioStreamId != NoStream && audioStreamId < 0)
                    audioStreamId = NoStream;

                VideoStreamId = videoStreamId;
                AudioStreamId = audioStreamId;

                if (VideoStreamId != NoStream)
                {
                    var codecPar = _formatContext->streams[VideoStreamId]->codecpar;
                    AVCodec* videoDec = avcodec_find_decoder(codecPar->codec_id);
                    if (videoDec == null)
                        throw new Exception($"No decoder found for video codec id {(int)codecPar->codec_id}");

                    _videoDecContext = avcodec_alloc_context3(videoDec);
                    if (_videoDecContext == null)
                        throw new Exception("avcodec_alloc_context3 failed for video");

                    int ret = avcodec_parameters_to_context(_videoDecContext, codecPar);
                    if (ret < 0)
                        throw new Exception($"avcodec_parameters_to_context error (video): {GetAvError(ret)}");

                    ret = avcodec_open2(_videoDecContext, videoDec, null);
                    if (ret < 0)
                        throw new Exception($"avcodec_open2 error (video): {GetAvError(ret)}");
                }

                if (AudioStreamId != NoStream)
                {
                    var codecPar = _formatContext->streams[AudioStreamId]->codecpar;
                    AVCodec* audioDec = avcodec_find_decoder(codecPar->codec_id);
                    if (audioDec == null)
                        throw new Exception($"No decoder found for audio codec id {(int)codecPar->codec_id}");

                    _audioDecContext = avcodec_alloc_context3(audioDec);
                    if (_audioDecContext == null)
                        throw new Exception("avcodec_alloc_context3 failed for audio");

                    int ret = avcodec_parameters_to_context(_audioDecContext, codecPar);
                    if (ret < 0)
                        throw new Exception($"avcodec_parameters_to_context error (audio): {GetAvError(ret)}");

                    ret = avcodec_open2(_audioDecContext, audioDec, null);
                    if (ret < 0)
                        throw new Exception($"avcodec_open2 error (audio): {GetAvError(ret)}");
                }

                if (startPts != 0 && VideoStreamId != NoStream)
                {
                    SeekToPts(startPts);
                    avcodec_flush_buffers(_videoDecContext);

                    if (AudioStreamId != NoStream)
                        avcodec_flush_buffers(_audioDecContext);
                }

                if (VideoStreamId != NoStream)
                {
                    if (_videoDecContext->width <= 0 || _videoDecContext->height <= 0)
                        throw new Exception($"Invalid video dimensions: {_videoDecContext->width}x{_videoDecContext->height}");

                    _rotationDegrees = GetVideoRotationDegrees(_formatContext->streams[VideoStreamId]);
                    bool swapWH = _rotationDegrees == 90 || _rotationDegrees == 270;

                    int displayW = swapWH ? _videoDecContext->height : _videoDecContext->width;
                    int displayH = swapWH ? _videoDecContext->width  : _videoDecContext->height;

                    var aspect = _videoDecContext->sample_aspect_ratio;
                    // Guard against unset/invalid SAR ({0,0}, {0,1}, negatives).
                    if (aspect.num <= 0 || aspect.den <= 0)
                    {
                        aspect.num = 1;
                        aspect.den = 1;
                    }
                    else if (swapWH)
                    {
                        (aspect.num, aspect.den) = (aspect.den, aspect.num);
                    }

                    // Natural height if we scale to fill the full 256px width.
                    int naturalHeight = (int)Math.Round(displayH * 256.0 / displayW * aspect.den / aspect.num);

                    int scaledWidth;
                    if (naturalHeight <= 192)
                    {
                        scaledWidth = 256;
                        FrameHeight = naturalHeight;
                    }
                    else
                    {
                        // The DS screen is only 192 lines tall: scale by height and pillarbox.
                        FrameHeight = 192;
                        scaledWidth = (int)Math.Round(displayW * 192.0 / displayH * aspect.num / aspect.den);
                    }

                    int mod8 = FrameHeight & 7;
                    if (mod8 != 0)
                    {
                        FrameHeight &= ~7;
                        if (mod8 >= 4 && FrameHeight + 8 <= 192)
                            FrameHeight += 8;
                    }

                    FrameHeight = Math.Clamp(FrameHeight, 8, 192);
                    scaledWidth = Math.Clamp((scaledWidth + 4) & ~7, 8, 256);

                    _videoScaledWidth = scaledWidth;
                    _videoXOffset     = ((256 - scaledWidth) / 2) & ~1;

                    _swsWidth  = swapWH ? FrameHeight : scaledWidth;
                    _swsHeight = swapWH ? scaledWidth : FrameHeight;

                    _framePool = new FramePool(256, FrameHeight);

                    if (_videoDecContext->pix_fmt == AVPixelFormat.AV_PIX_FMT_NONE)
                        throw new Exception("Unknown video pixel format (AV_PIX_FMT_NONE)");

                    _swsContext = sws_getContext(_videoDecContext->width, _videoDecContext->height,
                        _videoDecContext->pix_fmt,
                        _swsWidth, _swsHeight, AVPixelFormat.AV_PIX_FMT_BGRA,
                        (int)(SwsFlags.SWS_LANCZOS | SwsFlags.SWS_FULL_CHR_H_INT | SwsFlags.SWS_FULL_CHR_H_INP |
                              SwsFlags.SWS_ACCURATE_RND), null, null, null);
                    if (_swsContext == null)
                        throw new Exception(
                            $"sws_getContext failed ({_videoDecContext->width}x{_videoDecContext->height} {_videoDecContext->pix_fmt} -> {_swsWidth}x{_swsHeight})");
                }

                _packet = av_packet_alloc();
                _frame  = av_frame_alloc();
                if (_packet == null || _frame == null)
                    throw new Exception("Failed to allocate AVPacket/AVFrame");

                _audioSampleCount = 0;
                _audioReadOffset  = 0;
                _audioWriteOffset = 0;

                if (VideoStreamId != NoStream)
                {
                    nuint rgbSize = (nuint)(256 * FrameHeight * 4);
                    _rgbData = (byte*)NativeMemory.AlignedAlloc(rgbSize, 16);
                    if (_rgbData == null)
                        throw new OutOfMemoryException("Failed to allocate RGB frame buffer");

                    // Zero-initialize when pillarboxing so side bars are solid black.
                    if (_videoScaledWidth < 256)
                        NativeMemory.Clear(_rgbData, rgbSize);

                    _dstData     = new byte_ptrArray4();
                    _dstLinesize = new int_array4();

                    if (_rotationDegrees != 0)
                    {
                        nuint rotSize = (nuint)(_swsWidth * _swsHeight * 4);
                        _rotData = (byte*)NativeMemory.AlignedAlloc(rotSize, 16);
                        if (_rotData == null)
                            throw new OutOfMemoryException("Failed to allocate rotation frame buffer");

                        _dstData[0]     = _rotData;
                        _dstLinesize[0] = _swsWidth * 4;
                    }
                    else
                    {
                        _dstData[0]     = _rgbData + (long)_videoXOffset * 4;
                        _dstLinesize[0] = 256 * 4;
                    }

                    // Decode until at least one video frame is available (even if PTS is missing).
                    while (_frameQueue.Count == 0 && PumpData()) ;
                }

                if (AudioStreamId != NoStream)
                {
                    while (FirstAudioPktPos == -1 && PumpData()) ;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static int GetVideoRotationDegrees(AVStream* stream)
        {
            AVPacketSideData* sd = av_packet_side_data_get(
                stream->codecpar->coded_side_data,
                stream->codecpar->nb_coded_side_data,
                AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);

            if (sd == null || sd->data == null || sd->size < 9 * sizeof(int))
                return 0;

            int_array9 matrix = *(int_array9*)sd->data;
            double angle = av_display_rotation_get(in matrix);
            if (double.IsNaN(angle) || double.IsInfinity(angle))
                return 0;

            // Normalize to CCW multiples of 90 degrees: 0, 90, 180, 270.
            int deg = (int)Math.Round(angle / 90.0) * 90;
            deg = ((deg % 360) + 360) % 360;
            return deg;
        }

        private void ApplyRotationToRgb()
        {
            uint* src = (uint*)_rotData;
            uint* dst = (uint*)(_rgbData + (long)_videoXOffset * 4);
            int   sw  = _swsWidth;
            int   sh  = _swsHeight;

            switch (_rotationDegrees)
            {
                case 270: // 90° clockwise
                    for (int sy = 0; sy < sh; sy++)
                    {
                        int dx = sh - 1 - sy;
                        for (int sx = 0; sx < sw; sx++)
                            dst[sx * 256 + dx] = src[sy * sw + sx];
                    }
                    break;
                case 90: // 90° counter-clockwise
                    for (int sy = 0; sy < sh; sy++)
                    {
                        int dx = sy;
                        for (int sx = 0; sx < sw; sx++)
                            dst[(sw - 1 - sx) * 256 + dx] = src[sy * sw + sx];
                    }
                    break;
                case 180:
                    for (int sy = 0; sy < sh; sy++)
                    {
                        int dy = sh - 1 - sy;
                        for (int sx = 0; sx < sw; sx++)
                            dst[dy * 256 + (sw - 1 - sx)] = src[sy * sw + sx];
                    }
                    break;
            }
        }

        private static string GetAvError(int errnum)
        {
            byte* buf = stackalloc byte[AV_ERROR_MAX_STRING_SIZE];
            av_strerror(errnum, buf, (ulong)AV_ERROR_MAX_STRING_SIZE);
            return Marshal.PtrToStringAnsi((IntPtr)buf);
        }

        private void SeekToPts(long targetPts)
        {
            var stream = _formatContext->streams[VideoStreamId];

            long minPts = stream->start_time != AV_NOPTS_VALUE ? stream->start_time : 0;
            long maxPts = long.MaxValue;
            if (stream->duration > 0)
                maxPts = minPts + stream->duration - 1;
            if (maxPts < minPts)
                maxPts = minPts;

            long pts = Math.Clamp(targetPts, minPts, maxPts);

            int ret;

            // 1) Regular backward keyframe seek on the video stream.
            ret = av_seek_frame(_formatContext, VideoStreamId, pts, AVSEEK_FLAG_BACKWARD);
            if (ret >= 0)
                return;

            // 2) Generic seek in AV_TIME_BASE units on the format context (still keyframe-based).
            long tsInTimeBase = av_rescale_q(pts, stream->time_base, av_get_time_base_q());
            ret = av_seek_frame(_formatContext, -1, tsInTimeBase, AVSEEK_FLAG_BACKWARD);
            if (ret >= 0)
                return;

            // 3) Some demuxers without an index only support ANY-frame seeking.
            ret = av_seek_frame(_formatContext, VideoStreamId, pts, AVSEEK_FLAG_BACKWARD | AVSEEK_FLAG_ANY);
            if (ret >= 0)
                return;

            // 4) Last resort: seek back to the start of the stream.
            ret = av_seek_frame(_formatContext, VideoStreamId, minPts, AVSEEK_FLAG_BACKWARD);
            if (ret >= 0)
                return;

            throw new Exception($"av_seek_frame failed (requested pts {targetPts}, clamped to {pts}): {GetAvError(ret)}");
        }

        public AVRational GetFrameRate()
        {
            var stream = _formatContext->streams[VideoStreamId];
            var rate   = stream->r_frame_rate;
            if (rate.num <= 0 || rate.den <= 0)
                rate = stream->avg_frame_rate;
            if (rate.num <= 0 || rate.den <= 0)
                throw new Exception($"Invalid video frame rate: {rate.num}/{rate.den}");
            return rate;
        }

        public AVRational GetVideoTimeBase()
        {
            var tb = _formatContext->streams[VideoStreamId]->time_base;
            if (tb.num <= 0 || tb.den <= 0)
                throw new Exception($"Invalid video time base: {tb.num}/{tb.den}");
            return tb;
        }

        public long GetDuration()
        {
            var stream = _formatContext->streams[VideoStreamId];
            if (stream->duration > 0)
                return stream->duration;
            if (_formatContext->duration > 0)
                return av_rescale_q(_formatContext->duration, av_get_time_base_q(), stream->time_base);
            return 0;
        }

        public int GetAudioRate()
        {
            return TargetAudioRate;
        }

        private void DrainVideoFrames()
        {
            while (true)
            {
                int ret = avcodec_receive_frame(_videoDecContext, _frame);
                if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF)
                    return;
                if (ret < 0)
                    throw new Exception($"avcodec_receive_frame (video) error: {GetAvError(ret)}");

                long pts = _frame->best_effort_timestamp;
                if (pts != AV_NOPTS_VALUE)
                {
                    if (_hasVideoPts && pts <= _curVideoPts)
                    {
                        av_frame_unref(_frame);
                        continue;
                    }

                    if (FirstVideoPts == AV_NOPTS_VALUE)
                        FirstVideoPts = pts;

                    _curVideoPts = pts;
                    _hasVideoPts = true;
                }

                sws_scale(_swsContext, _frame->data, _frame->linesize, 0,
                    _videoDecContext->height, _dstData, _dstLinesize);

                if (_rotationDegrees != 0)
                    ApplyRotationToRgb();

                var refFrame = _framePool.AcquireFrame();
                refFrame.Frame.FromRgba32(_rgbData, 256 * 4);
                _frameQueue.Enqueue(refFrame);

                av_frame_unref(_frame);
            }
        }

        private void EnsureAudioCapacity(int additionalSamples)
        {
            long required = (long)_audioSampleCount + additionalSamples;
            if (required <= _leftBuffer.Length)
                return;

            long newCapacity = _leftBuffer.Length;
            while (newCapacity < required)
                newCapacity *= 2;

            const long maxCapacity = 16L * 1024 * 1024; // ~128 MiB across both channels
            if (required > maxCapacity)
                throw new Exception($"Audio buffer overflow (required {required} samples).");
            if (newCapacity > maxCapacity)
                newCapacity = maxCapacity;

            var newLeft  = new short[newCapacity];
            var newRight = new short[newCapacity];

            if (_audioSampleCount > 0)
            {
                if (_audioReadOffset + _audioSampleCount <= _leftBuffer.Length)
                {
                    Array.Copy(_leftBuffer, _audioReadOffset, newLeft, 0, _audioSampleCount);
                    Array.Copy(_rightBuffer, _audioReadOffset, newRight, 0, _audioSampleCount);
                }
                else
                {
                    int firstHalf = _leftBuffer.Length - _audioReadOffset;
                    Array.Copy(_leftBuffer, _audioReadOffset, newLeft, 0, firstHalf);
                    Array.Copy(_rightBuffer, _audioReadOffset, newRight, 0, firstHalf);
                    int secondHalf = _audioSampleCount - firstHalf;
                    Array.Copy(_leftBuffer, 0, newLeft, firstHalf, secondHalf);
                    Array.Copy(_rightBuffer, 0, newRight, firstHalf, secondHalf);
                }
            }

            _leftBuffer       = newLeft;
            _rightBuffer      = newRight;
            _audioReadOffset  = 0;
            _audioWriteOffset = _audioSampleCount;
        }

        private void DrainAudioFrames()
        {
            byte** outBufs = stackalloc byte*[2];
            while (true)
            {
                int ret = avcodec_receive_frame(_audioDecContext, _frame);
                if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF)
                    return;
                if (ret < 0)
                    throw new Exception($"avcodec_receive_frame (audio) error: {GetAvError(ret)}");

                long pts = _frame->best_effort_timestamp;
                if (pts != AV_NOPTS_VALUE)
                {
                    if (_hasAudioPts && pts <= _curAudioPts)
                    {
                        av_frame_unref(_frame);
                        continue;
                    }

                    _curAudioPts = pts;
                    _hasAudioPts = true;
                }

                if (FirstAudioPktPos == -1)
                    FirstAudioPktPos = 0;

                if (_frame->sample_rate <= 0)
                {
                    av_frame_unref(_frame);
                    continue;
                }

                if (_swrContext == null)
                {
                    var             inChLayout = &_frame->ch_layout;
                    AVChannelLayout outChLayout;
                    av_channel_layout_from_mask(&outChLayout, AV_CH_LAYOUT_STEREO);

                    var inSampleFmt = (AVSampleFormat)_frame->format;
                    if (inSampleFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
                        inSampleFmt = _audioDecContext->sample_fmt;

                    fixed (SwrContext** swr = &_swrContext)
                    {
                        int result = swr_alloc_set_opts2(swr,
                            &outChLayout, AVSampleFormat.AV_SAMPLE_FMT_S16P, TargetAudioRate,
                            inChLayout, inSampleFmt, _frame->sample_rate,
                            0, null);
                        if (result < 0)
                            throw new Exception($"swr_alloc_set_opts2 error: {GetAvError(result)}");
                    }

                    int initRet = swr_init(_swrContext);
                    if (initRet < 0)
                        throw new Exception($"swr_init error: {GetAvError(initRet)}");
                }

                int outSamples = (int)av_rescale_rnd(
                    swr_get_delay(_swrContext, _frame->sample_rate) + _frame->nb_samples, TargetAudioRate,
                    _frame->sample_rate, AVRounding.AV_ROUND_UP);

                if (outSamples <= 0)
                {
                    av_frame_unref(_frame);
                    continue;
                }

                // Grow the ring buffer dynamically so large packets (e.g. PCM flush from loudnorm) never overflow.
                EnsureAudioCapacity(outSamples);

                if (_audioWriteOffset + outSamples <= _leftBuffer.Length)
                {
                    fixed (short* leftPtr = _leftBuffer, rightPtr = _rightBuffer)
                    {
                        outBufs[0] = (byte*)&leftPtr[_audioWriteOffset];
                        outBufs[1] = (byte*)&rightPtr[_audioWriteOffset];
                        outSamples = swr_convert(_swrContext, outBufs, outSamples, (byte**)&_frame->data,
                            _frame->nb_samples);
                        if (outSamples < 0)
                            throw new Exception($"swr_convert error: {GetAvError(outSamples)}");
                    }
                }
                else
                {
                    var leftBuf  = new short[outSamples];
                    var rightBuf = new short[outSamples];
                    fixed (short* leftPtr = leftBuf, rightPtr = rightBuf)
                    {
                        outBufs[0] = (byte*)leftPtr;
                        outBufs[1] = (byte*)rightPtr;
                        outSamples = swr_convert(_swrContext, outBufs, outSamples, (byte**)&_frame->data,
                            _frame->nb_samples);
                        if (outSamples < 0)
                            throw new Exception($"swr_convert error: {GetAvError(outSamples)}");
                    }

                    int firstHalf = _leftBuffer.Length - _audioWriteOffset;
                    if (firstHalf > outSamples)
                        firstHalf = outSamples;
                    Array.Copy(leftBuf, 0, _leftBuffer, _audioWriteOffset, firstHalf);
                    Array.Copy(rightBuf, 0, _rightBuffer, _audioWriteOffset, firstHalf);
                    if (firstHalf != outSamples)
                    {
                        int secondHalf = outSamples - firstHalf;
                        Array.Copy(leftBuf, firstHalf, _leftBuffer, 0, secondHalf);
                        Array.Copy(rightBuf, firstHalf, _rightBuffer, 0, secondHalf);
                    }
                }

                _audioWriteOffset = (_audioWriteOffset + outSamples) % _leftBuffer.Length;
                _audioSampleCount += outSamples;

                av_frame_unref(_frame);
            }
        }

        private void SendPacketAndDrain(AVCodecContext* ctx, AVPacket* pkt, bool isVideo)
        {
            while (true)
            {
                int ret = avcodec_send_packet(ctx, pkt);
                if (ret == AVERROR(EAGAIN))
                {
                    if (isVideo)
                        DrainVideoFrames();
                    else
                        DrainAudioFrames();
                    continue;
                }

                if (ret == AVERROR_EOF)
                    return;

                // Some slightly damaged packets may return AVERROR_INVALIDDATA; drain and move on.
                if (ret == AVERROR_INVALIDDATA)
                    return;

                if (ret < 0)
                    throw new Exception($"avcodec_send_packet error: {GetAvError(ret)}");

                break;
            }

            if (isVideo)
                DrainVideoFrames();
            else
                DrainAudioFrames();
        }

        private bool PumpData()
        {
            if (_eofFlushed)
                return false;

            int ret = av_read_frame(_formatContext, _packet);
            if (ret < 0)
            {
                // Flush decoders on EOF (or non-recoverable read error) so trailing B/reordered frames aren't lost.
                _eofFlushed = true;
                if (VideoStreamId != NoStream)
                {
                    avcodec_send_packet(_videoDecContext, null);
                    DrainVideoFrames();
                }

                if (AudioStreamId != NoStream)
                {
                    avcodec_send_packet(_audioDecContext, null);
                    DrainAudioFrames();
                }

                return false;
            }

            try
            {
                if (_packet->stream_index == VideoStreamId)
                    SendPacketAndDrain(_videoDecContext, _packet, true);
                else if (_packet->stream_index == AudioStreamId)
                    SendPacketAndDrain(_audioDecContext, _packet, false);
            }
            finally
            {
                av_packet_unref(_packet);
            }

            return true;
        }

        public RefFrame GetNextFrame()
        {
            if (VideoStreamId == NoStream)
                return null;

            while (_frameQueue.Count == 0)
            {
                if (!PumpData())
                {
                    if (_frameQueue.Count == 0)
                        return null;
                    break;
                }
            }

            return _frameQueue.Dequeue();
        }

        public int GetAudioSamples(short[] leftDst, short[] rightDst, int count)
        {
            if (AudioStreamId == NoStream)
                return 0;

            if (count > _leftBuffer.Length)
                throw new Exception("Requesting too much audio data");

            while (_audioSampleCount < count)
            {
                if (!PumpData())
                {
                    count = _audioSampleCount;
                    break;
                }
            }

            if (count == 0)
                return 0;

            if (_audioReadOffset + count <= _leftBuffer.Length)
            {
                Array.Copy(_leftBuffer, _audioReadOffset, leftDst, 0, count);
                Array.Copy(_rightBuffer, _audioReadOffset, rightDst, 0, count);
            }
            else
            {
                int firstHalf = _leftBuffer.Length - _audioReadOffset;
                Array.Copy(_leftBuffer, _audioReadOffset, leftDst, 0, firstHalf);
                Array.Copy(_rightBuffer, _audioReadOffset, rightDst, 0, firstHalf);
                int secondHalf = count - firstHalf;
                Array.Copy(_leftBuffer, 0, leftDst, firstHalf, secondHalf);
                Array.Copy(_rightBuffer, 0, rightDst, firstHalf, secondHalf);
            }

            _audioReadOffset += count;
            if (_audioReadOffset >= _leftBuffer.Length)
                _audioReadOffset -= _leftBuffer.Length;
            _audioSampleCount -= count;
            return count;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_packet != null)
            {
                fixed (AVPacket** packet = &_packet)
                    av_packet_free(packet);
            }

            if (_frame != null)
            {
                fixed (AVFrame** frame = &_frame)
                    av_frame_free(frame);
            }

            if (_swsContext != null)
            {
                sws_freeContext(_swsContext);
                _swsContext = null;
            }

            if (_swrContext != null)
            {
                fixed (SwrContext** swrContext = &_swrContext)
                    swr_free(swrContext);
            }

            if (_audioDecContext != null)
            {
                fixed (AVCodecContext** audioDecContext = &_audioDecContext)
                    avcodec_free_context(audioDecContext);
            }

            if (_videoDecContext != null)
            {
                fixed (AVCodecContext** videoDecContext = &_videoDecContext)
                    avcodec_free_context(videoDecContext);
            }

            if (_formatContext != null)
            {
                fixed (AVFormatContext** formatContext = &_formatContext)
                    avformat_close_input(formatContext);
            }

            if (_rgbData != null)
            {
                NativeMemory.AlignedFree(_rgbData);
                _rgbData = null;
            }

            if (_rotData != null)
            {
                NativeMemory.AlignedFree(_rotData);
                _rotData = null;
            }

            GC.SuppressFinalize(this);
        }

        ~FFMpegDecoder()
        {
            Dispose();
        }
    }
}
