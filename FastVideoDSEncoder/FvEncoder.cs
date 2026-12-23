using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace Gericom.FastVideoDSEncoder
{
    public class FvEncoder
    {
        private const int  AudioFrameSize = 256;
        private const uint MaxFrameLen    = 0x1FFFFu & ~3u;
        private const uint MaxAudioFrames = 0x7FFFu;

        public int[] JobProgess;

        public int[] JobFrameCount;

        public List<(int localFrame, uint offset)>[] JobKeyFrames;

        public uint[] JobFileSize;

        public int MaxGopLength = 250;

        private FvEncoder() { }

        private record EncoderParams(int JobId, string DestinationPath, FFMpegDecoder Decoder, int StartFrame,
            int EndFrame, int VideoRateNum, int VideoRateDen, int AudioRate);

        private void EncoderThreadMain(object encParams)
        {
            var (jobId, dstPath, decoder, startFrame, endFrame, videoRateNum, videoRateDen, audioRate) =
                (EncoderParams)encParams;

            var dummyAudioBuf = new byte[4 + (AudioFrameSize / 2)];
            using (decoder)
            using (var outStream = File.Create(dstPath))
            {
                if (endFrame <= startFrame)
                {
                    JobFrameCount[jobId] = 0;
                    JobFileSize[jobId]   = 0;
                    Volatile.Write(ref JobProgess[jobId], startFrame);
                    return;
                }

                var encoder = new Gericom.FastVideoDS.FastVideoDSEncoder(256, decoder.FrameHeight, 30, 0, MaxGopLength);

                int inFrame  = startFrame;
                int outFrame = startFrame;

                while (true)
                {
                    if (inFrame < endFrame)
                    {
                        var frameData = decoder.GetNextFrame();
                        if (frameData != null)
                        {
                            encoder.SendFrame(frameData);
                            if (++inFrame == endFrame)
                                encoder.Flush();
                        }
                        else
                        {
                            inFrame = endFrame;
                            encoder.Flush();
                        }
                    }

                    var encData = encoder.ReceiveFrame();
                    if (encData != null)
                    {
                        long expectedSamples = (long)audioRate * (outFrame + 1) * videoRateDen / videoRateNum;
                        long audioSamplesWritten = ((long)audioRate * outFrame * videoRateDen / videoRateNum) /
                            AudioFrameSize * AudioFrameSize;
                        int newSamples  = (int)(expectedSamples - audioSamplesWritten);
                        int audioFrames = newSamples > 0 ? newSamples / AudioFrameSize : 0;

                        if (audioFrames > MaxAudioFrames)
                            throw new InvalidOperationException(
                                $"Audio frame count ({audioFrames}) exceeds format limit ({MaxAudioFrames}).");

                        long curPos = outStream.Position;
                        if (curPos > uint.MaxValue)
                            throw new InvalidOperationException("Output .fv file exceeds the 4 GiB format limit.");

                        uint frameLen = (uint)((encData.Data.Length + 3) & ~3);
                        if (frameLen > MaxFrameLen)
                            throw new InvalidOperationException(
                                $"Encoded video frame {outFrame} is {frameLen} bytes, exceeding format limit ({MaxFrameLen} bytes).");

                        uint sizeField = (frameLen & 0x1FFFFu) | ((uint)audioFrames << 17);
                        outStream.WriteByte((byte)(sizeField & 0xFF));
                        outStream.WriteByte((byte)((sizeField >> 8) & 0xFF));
                        outStream.WriteByte((byte)((sizeField >> 16) & 0xFF));
                        outStream.WriteByte((byte)((sizeField >> 24) & 0xFF));
                        outStream.Write(encData.Data);
                        for (int i = encData.Data.Length; i < frameLen; i++)
                            outStream.WriteByte(0);

                        for (int j = 0; j < audioFrames; j++)
                        {
                            outStream.Write(dummyAudioBuf);
                            outStream.Write(dummyAudioBuf);
                        }

                        if (encData.Type == Gericom.FastVideoDS.FastVideoDSEncoder.FvFrameType.IFrame)
                            JobKeyFrames[jobId].Add((outFrame - startFrame, (uint)curPos));

                        outFrame++;

                        Volatile.Write(ref JobProgess[jobId], outFrame);
                    }

                    if (inFrame >= endFrame && encoder.FrameQueueEmpty)
                        break;
                }

                if (outStream.Length > uint.MaxValue)
                    throw new InvalidOperationException("Encoded chunk exceeds the 4 GiB format limit.");

                JobFrameCount[jobId] = outFrame - startFrame;
                JobFileSize[jobId]   = (uint)outStream.Length;
            }
        }

        private static void WriteProgressBar(int done, int total, string label)
        {
            if (!Console.IsOutputRedirected)
            {
                int consoleWidth;
                try
                {
                    consoleWidth = Console.BufferWidth;
                }
                catch (IOException)
                {
                    consoleWidth = 0;
                }

                if (consoleWidth >= 4)
                {
                    int barWidth = consoleWidth - 3;
                    int filled   = total > 0 ? (int)Math.Clamp((long)barWidth * done / total, 0, barWidth) : barWidth;
                    Console.SetCursorPosition(0, Console.GetCursorPosition().Top);
                    Console.Write('[');
                    Console.Write(new string('#', filled));
                    Console.Write(new string('.', barWidth - filled));
                    Console.Write(']');
                    return;
                }
            }

            int pct = total > 0 ? (int)Math.Clamp(100L * done / total, 0, 100) : 100;
            Console.WriteLine($"{label}: {pct}%");
        }

        public static void Encode(string inFile, string outFile, int jobCount = 1)
        {
            if (!Avx2.IsSupported)
                throw new Exception("Avx2 instruction support not available");

            if (jobCount < 1)
                throw new ArgumentOutOfRangeException(nameof(jobCount), jobCount, "Job count must be at least 1.");

            var context = new FvEncoder();

            int videoStream;
            int audioStream;
            long duration;
            FFmpeg.AutoGen.AVRational timeBase;
            FFmpeg.AutoGen.AVRational videoRate;
            int audioRate;
            int frameHeight;

            using (var probeDecoder = new FFMpegDecoder(inFile, videoStreamId: FFMpegDecoder.StreamAuto,
                       audioStreamId: FFMpegDecoder.StreamAuto))
            {
                videoStream = probeDecoder.VideoStreamId;
                audioStream = probeDecoder.AudioStreamId;
                duration    = probeDecoder.GetDuration();
                timeBase    = probeDecoder.GetVideoTimeBase();
                videoRate   = probeDecoder.GetFrameRate();
                audioRate   = probeDecoder.GetAudioRate();
                frameHeight = probeDecoder.FrameHeight;
            }

            int ptsToFrame(long pts)
            {
                long frame = pts * timeBase.num * videoRate.num / ((long)timeBase.den * videoRate.den);
                return (int)Math.Clamp(frame, 0, int.MaxValue - 1);
            }

            // Build unique, monotonically increasing per-job decoders so duplicate keyframe
            // seeks on short/low-keyframe videos never overlap or cause endFrame < startFrame.
            var activeDecoders = new List<(FFMpegDecoder Decoder, int StartFrame)>();
            try
            {
                if (jobCount <= 1 || duration <= 0)
                {
                    var d = new FFMpegDecoder(inFile, 0, videoStream, FFMpegDecoder.NoStream);
                    activeDecoders.Add((d, 0));
                }
                else
                {
                    long partDuration = duration / jobCount;
                    for (int i = 0; i < jobCount; i++)
                    {
                        var d = new FFMpegDecoder(inFile, partDuration * i, videoStream, FFMpegDecoder.NoStream);

                        if (i == 0)
                        {
                            activeDecoders.Add((d, 0));
                            continue;
                        }

                        if (d.FirstVideoPts == FFmpeg.AutoGen.ffmpeg.AV_NOPTS_VALUE)
                        {
                            d.Dispose();
                            continue;
                        }

                        int startFrame = ptsToFrame(d.FirstVideoPts);
                        if (startFrame <= activeDecoders[^1].StartFrame)
                        {
                            // Seek landed on the same (or earlier) keyframe as previous job: skip duplicate.
                            d.Dispose();
                            continue;
                        }

                        activeDecoders.Add((d, startFrame));
                    }
                }
            }
            catch
            {
                foreach (var (d, _) in activeDecoders)
                    d.Dispose();
                throw;
            }

            int actualJobCount = activeDecoders.Count;
            context.JobProgess    = new int[actualJobCount];
            context.JobFrameCount = new int[actualJobCount];
            context.JobKeyFrames  = new List<(int, uint)>[actualJobCount];
            context.JobFileSize   = new uint[actualJobCount];

            var startFrames = new int[actualJobCount];
            var endFrames   = new int[actualJobCount];
            var tempFiles   = new string[actualJobCount];
            var tasks       = new Task[actualJobCount];

            int estimatedTotalFrames = duration > 0 ? Math.Max(ptsToFrame(duration), 0) : 0;

            try
            {
                for (int i = 0; i < actualJobCount; i++)
                {
                    int startFrame = activeDecoders[i].StartFrame;
                    int endFrame = i == actualJobCount - 1
                        ? int.MaxValue
                        : activeDecoders[i + 1].StartFrame;

                    startFrames[i]          = startFrame;
                    endFrames[i]            = endFrame;
                    tempFiles[i]            = $"{outFile}.{i}";
                    context.JobProgess[i]   = startFrame;
                    context.JobKeyFrames[i] = new();

                    tasks[i] = Task.Factory.StartNew(context.EncoderThreadMain,
                        new EncoderParams(i, tempFiles[i], activeDecoders[i].Decoder, startFrame, endFrame,
                            videoRate.num, videoRate.den, audioRate),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }

                Console.WriteLine($"Encoding video with {actualJobCount} job(s) ...");
                var stopwatch = Stopwatch.StartNew();
                while (true)
                {
                    bool allDone = true;
                    for (int i = 0; i < actualJobCount; i++)
                    {
                        if (!tasks[i].IsCompleted)
                        {
                            allDone = false;
                            break;
                        }
                    }

                    int doneFrames = 0;
                    for (int i = 0; i < actualJobCount; i++)
                        doneFrames += Volatile.Read(ref context.JobProgess[i]) - startFrames[i];

                    int progressTotal = estimatedTotalFrames > 0
                        ? Math.Max(estimatedTotalFrames, doneFrames)
                        : (actualJobCount > 1 ? endFrames[^1] : 0);

                    if (progressTotal > 0)
                        WriteProgressBar(doneFrames, progressTotal, "Progress");
                    else
                        Console.WriteLine($"Frames encoded: {doneFrames}");

                    if (allDone)
                    {
                        Console.WriteLine();
                        break;
                    }

                    Thread.Sleep(500);
                }

                // Re-throw any exception raised by worker tasks.
                Task.WaitAll(tasks);

                uint totalFrames   = 0;
                uint keyFrameCount = 0;
                ulong totalChunkBytes = 0;
                for (int i = 0; i < actualJobCount; i++)
                {
                    totalFrames     += (uint)context.JobFrameCount[i];
                    keyFrameCount   += (uint)context.JobKeyFrames[i].Count;
                    totalChunkBytes += context.JobFileSize[i];
                }

                ulong headerSize = 0x1CUL + (ulong)keyFrameCount * 8UL;
                if (headerSize + totalChunkBytes > uint.MaxValue)
                    throw new InvalidOperationException("Output .fv file exceeds the 4 GiB format limit.");

                var audioBlockL = new short[AudioFrameSize];
                var audioBlockR = new short[AudioFrameSize];

                using (var outStream = File.Create(outFile))
                {
                    var header = new byte[headerSize];
                    header[0] = (byte)'F';
                    header[1] = (byte)'V';
                    header[2] = (byte)'D';
                    header[3] = (byte)'S';
                    var headerSpan = header.AsSpan();
                    headerSpan.WriteLe<ushort>(0x04, 256);
                    headerSpan.WriteLe<ushort>(0x06, (ushort)frameHeight);
                    headerSpan.WriteLe<uint>(0x08, (uint)videoRate.num);
                    headerSpan.WriteLe<uint>(0x0C, (uint)videoRate.den);
                    headerSpan.WriteLe<ushort>(0x10, (ushort)audioRate);
                    headerSpan.WriteLe<ushort>(0x12, 2);
                    headerSpan.WriteLe<uint>(0x14, totalFrames);
                    headerSpan.WriteLe<uint>(0x18, keyFrameCount);

                    uint jobOffset    = (uint)header.Length;
                    uint frameBase    = 0;
                    int  headerOffset = 0x1C;
                    for (int i = 0; i < actualJobCount; i++)
                    {
                        foreach (var (localFrame, offset) in context.JobKeyFrames[i])
                        {
                            headerSpan.WriteLe<uint>(headerOffset, frameBase + (uint)localFrame);
                            headerSpan.WriteLe<uint>(headerOffset + 4, jobOffset + offset);
                            headerOffset += 8;
                        }

                        frameBase += (uint)context.JobFrameCount[i];
                        jobOffset += context.JobFileSize[i];
                    }

                    outStream.Write(header);

                    for (int i = 0; i < actualJobCount; i++)
                    {
                        if (File.Exists(tempFiles[i]))
                        {
                            using (var partStream = File.OpenRead(tempFiles[i]))
                                partStream.CopyTo(outStream);

                            File.Delete(tempFiles[i]);
                            tempFiles[i] = null;
                        }
                    }

                    stopwatch.Stop();
                    Console.WriteLine($"Video encoding done in {stopwatch.Elapsed} ({totalFrames} frames)");

                    Console.WriteLine("Encoding audio...");

                    stopwatch = Stopwatch.StartNew();

                    using (var audioDec = new FFMpegDecoder(inFile, 0, FFMpegDecoder.NoStream, audioStream))
                    {
                        outStream.Position = header.Length;
                        var sizeBuf = new byte[4];

                        int f = 0;
                        int totalFramesInt = (int)totalFrames;
                        var audioTask = Task.Factory.StartNew(() =>
                        {
                            Adpcm.AdpcmState lastLeft  = null;
                            Adpcm.AdpcmState lastRight = null;
                            for (int frameIdx = 0; frameIdx < totalFramesInt; frameIdx++)
                            {
                                int read = ReadExactlyOrPartial(outStream, sizeBuf);
                                if (read < 4)
                                    throw new EndOfStreamException(
                                        $"Unexpected end of stream while reading video frame header {frameIdx}/{totalFramesInt}.");

                                uint sizeField   = BinaryPrimitives.ReadUInt32LittleEndian(sizeBuf);
                                uint frameLen    = sizeField & 0x1FFFFu;
                                uint audioFrames = sizeField >> 17;

                                outStream.Position += frameLen;

                                for (int j = 0; j < audioFrames; j++)
                                {
                                    Array.Clear(audioBlockL, 0, audioBlockL.Length);
                                    Array.Clear(audioBlockR, 0, audioBlockR.Length);
                                    audioDec.GetAudioSamples(audioBlockL, audioBlockR, AudioFrameSize);
                                    (var data, lastLeft) = Adpcm.Encode(audioBlockL, lastLeft, true);
                                    outStream.Write(data);

                                    (data, lastRight) = Adpcm.Encode(audioBlockR, lastRight, true);
                                    outStream.Write(data);
                                }

                                Volatile.Write(ref f, frameIdx + 1);
                            }
                        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                        while (!audioTask.IsCompleted)
                        {
                            WriteProgressBar(Volatile.Read(ref f), totalFramesInt, "Audio progress");
                            Thread.Sleep(500);
                        }

                        // Re-throw any exception raised during audio encoding.
                        audioTask.GetAwaiter().GetResult();

                        WriteProgressBar(totalFramesInt, totalFramesInt, "Audio progress");
                        Console.WriteLine();
                    }

                    stopwatch.Stop();
                    Console.WriteLine($"Audio encoding done in {stopwatch.Elapsed}");
                }
            }
            finally
            {
                for (int i = 0; i < tempFiles.Length; i++)
                {
                    if (tempFiles[i] != null && File.Exists(tempFiles[i]))
                    {
                        try
                        {
                            File.Delete(tempFiles[i]);
                        }
                        catch
                        {
                            // Best-effort cleanup of temp chunk files.
                        }
                    }
                }
            }
        }

        private static int ReadExactlyOrPartial(Stream stream, byte[] buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                    break;
                totalRead += read;
            }
            return totalRead;
        }
    }
}
