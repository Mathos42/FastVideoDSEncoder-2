using System;
using System.Buffers.Binary;
using System.IO;

namespace Gericom.FastVideoDSInfo
{
    internal class Program
    {
        static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: FastVideoDSInfo <input.fv> <output.csv>");
                return 1;
            }

            using var stream = File.OpenRead(args[0]);
            if (stream.Length < 0x24)
            {
                Console.Error.WriteLine("Invalid .fv file: file is too small.");
                return 1;
            }

            stream.Position = 0x20;
            var keyFrame0OffsBuf = new byte[4];
            if (ReadFull(stream, keyFrame0OffsBuf) < 4)
            {
                Console.Error.WriteLine("Invalid .fv file: failed to read first keyframe offset.");
                return 1;
            }

            stream.Position = BinaryPrimitives.ReadUInt32LittleEndian(keyFrame0OffsBuf);
            using var csvStream = File.CreateText(args[1]);
            csvStream.WriteLine("frame;type;size;audioBlocks");
            var frameHeaderBuf = new byte[4];
            int frame          = 0;
            while (true)
            {
                if (ReadFull(stream, frameHeaderBuf) < 4)
                    break;
                uint frameHeader = BinaryPrimitives.ReadUInt32LittleEndian(frameHeaderBuf);
                uint frameLen    = frameHeader & 0x1FFFFu;
                uint audioFrames = frameHeader >> 17;
                if (frameLen < 2)
                {
                    Console.Error.WriteLine($"Invalid frame header at frame {frame}: frameLen={frameLen} (< 2).");
                    return 1;
                }

                if (ReadFull(stream, frameHeaderBuf.AsSpan(0, 2)) < 2)
                    break;
                bool isPFrame = (BinaryPrimitives.ReadUInt16LittleEndian(frameHeaderBuf) >> 15) == 1;
                csvStream.WriteLine($"{frame};{(isPFrame ? "P" : "I")};{frameLen};{audioFrames}");
                stream.Position += frameLen - 2;
                stream.Position += (long)audioFrames * 132 * 2;
                frame++;
            }

            return 0;
        }

        private static int ReadFull(Stream stream, Span<byte> buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(total));
                if (read == 0)
                    break;
                total += read;
            }
            return total;
        }
    }
}
