using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NAudio.Wave;

namespace DesktopAICompanion.RemembranceModule
{
    // The mixed recording is 16-bit mono PCM. Read it by sample position so Whisper can receive exactly the
    // selected audio, even for a short gap between two captioned utterances.
    internal static class CaptionAudio
    {
        private const int FrameMilliseconds = 100;
        private const int MinimumActiveFrames = 2;
        private const int QuietFramesBetweenRuns = 20;

        private static WaveFileReader Open(string wav)
        {
            var reader = new WaveFileReader(wav);
            WaveFormat f = reader.WaveFormat;
            if (f.Encoding == WaveFormatEncoding.Pcm && f.BitsPerSample == 16 && f.Channels == 1 &&
                f.SampleRate == TrackConverter.TargetRate) return reader;
            reader.Dispose();
            throw new InvalidDataException("Unexpected recording format");
        }

        private static long BytesAt(TimeSpan time) =>
            (time.Ticks * TrackConverter.TargetRate / TimeSpan.TicksPerSecond) * sizeof(short);

        private static TimeSpan TimeAt(long position) =>
            TimeSpan.FromTicks(position / sizeof(short) * TimeSpan.TicksPerSecond / TrackConverter.TargetRate);

        internal static List<CaptionInterval> ActiveRanges(string wav, CaptionInterval gap)
        {
            var result = new List<CaptionInterval>();
            using var input = Open(wav);
            long start = Math.Min(input.Length, BytesAt(gap.Start));
            long stop = Math.Min(input.Length, BytesAt(gap.End));
            input.Position = start;
            var frame = new byte[TrackConverter.TargetRate * sizeof(short) * FrameMilliseconds / 1000];
            long first = 0, last = 0;
            int active = 0, consecutive = 0, longest = 0, quiet = 0;
            void FinishRun()
            {
                if (longest >= MinimumActiveFrames)
                    result.Add(new CaptionInterval(TimeAt(Math.Max(start, first - frame.Length * 2)),
                        TimeAt(Math.Min(stop, last + frame.Length * 2))));
                active = consecutive = longest = quiet = 0;
            }
            while (input.Position < stop)
            {
                long at = input.Position;
                int count = (int)Math.Min(frame.Length, stop - at);
                input.ReadExactly(frame, 0, count);
                double sum = 0;
                for (int i = 0; i < count; i += 2)
                {
                    double sample = BitConverter.ToInt16(frame, i) / 32768.0;
                    sum += sample * sample;
                }
                if (TrackMeter.Db(sum / (count / sizeof(short))) >= WatchTuning.ActiveAtLeastDb)
                {
                    if (active == 0) first = at;
                    last = input.Position;
                    active++;
                    longest = Math.Max(longest, ++consecutive);
                    quiet = 0;
                }
                else
                {
                    consecutive = 0;
                    if (active > 0 && ++quiet >= QuietFramesBetweenRuns) FinishRun();
                }
            }
            FinishRun();
            return result;
        }

        internal static void WriteWave(Stream destination, string wav, CaptionInterval span)
        {
            using var input = Open(wav);
            long from = Math.Min(input.Length, BytesAt(span.Start)), to = Math.Min(input.Length, BytesAt(span.End));
            uint bytes = checked((uint)(to - from));
            if (bytes == 0) throw new EndOfStreamException();
            input.Position = from;
            using var writer = new BinaryWriter(destination, Encoding.ASCII, leaveOpen: true);
            writer.Write("RIFF"u8);
            writer.Write(checked(bytes + 36u));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(TrackConverter.TargetRate);
            writer.Write(TrackConverter.TargetRate * sizeof(short));
            writer.Write((short)sizeof(short));
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            var buffer = new byte[65536];
            while (input.Position < to)
            {
                int count = (int)Math.Min(buffer.Length, to - input.Position);
                input.ReadExactly(buffer, 0, count);
                writer.Write(buffer, 0, count);
            }
        }
    }
}
