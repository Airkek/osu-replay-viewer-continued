using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace osu_replay_renderer_netcore.Audio
{
    internal delegate void AudioPcmWriter(ReadOnlySpan<byte> pcm);

    internal sealed class RecordedAudioMixer
    {
        private const int chunkSamples = 4096;
        private readonly AudioFormat format;
        private readonly List<VoiceEvent> events = new();
        private readonly object eventsLock = new();
        private int nextVoiceId;

        private enum EventKind
        {
            Start,
            Update,
            Stop
        }

        private readonly record struct VoiceEvent(long Sample, int Order, EventKind Kind, int Id,
            AudioBuffer Buffer = null, double Gain = 1, double Rate = 1, bool Loop = false);

        public RecordedAudioMixer(AudioFormat format)
        {
            ArgumentNullException.ThrowIfNull(format);
            if (format.SampleRate <= 0 || format.Channels <= 0 || format.PCMSize is < 1 or > 4)
                throw new ArgumentOutOfRangeException(nameof(format));
            this.format = format.CreateCopy();
        }

        public int StartVoice(long outputSample, AudioBuffer buffer, double gain, double rate = 1, bool loop = false)
        {
            ValidateSample(outputSample);
            ArgumentNullException.ThrowIfNull(buffer);
            if (buffer.Format.SampleRate <= 0 || buffer.Format.Channels <= 0)
                throw new ArgumentOutOfRangeException(nameof(buffer));
            ValidateGain(gain);
            StreamingAudioMixer.ValidateRate(rate);
            lock (eventsLock)
            {
                int id = checked(++nextVoiceId);
                events.Add(new VoiceEvent(outputSample, events.Count, EventKind.Start, id, buffer, gain, rate, loop));
                return id;
            }
        }

        public void UpdateVoice(long sample, int id, double gain, double rate)
        {
            ValidateSample(sample);
            ValidateGain(gain);
            StreamingAudioMixer.ValidateRate(rate);
            lock (eventsLock)
            {
                ValidateId(id);
                events.Add(new VoiceEvent(sample, events.Count, EventKind.Update, id, Gain: gain, Rate: rate));
            }
        }

        public void StopVoice(long sample, int id)
        {
            ValidateSample(sample);
            lock (eventsLock)
            {
                ValidateId(id);
                events.Add(new VoiceEvent(sample, events.Count, EventKind.Stop, id));
            }
        }

        public void Render(long totalSamples, string musicPcmPath, double musicGain, AudioPcmWriter write)
        {
            ValidateSample(totalSamples);
            ValidateGain(musicGain);
            ArgumentNullException.ThrowIfNull(write);
            using var music = musicPcmPath == null ? null : File.OpenRead(musicPcmPath);
            if (music != null && music.Length != checked(totalSamples * format.Channels * sizeof(float)))
                throw new InvalidDataException("The rendered music PCM length does not match the output timeline");
            new Playback(this, musicGain, write).Advance(music, totalSamples, final: true);
        }

        internal sealed class Playback(RecordedAudioMixer timeline, double musicGain, AudioPcmWriter write)
        {
            private readonly AudioFormat format = timeline.format;
            private readonly StreamingAudioMixer mixer = new(timeline.format);
            private readonly Dictionary<int, StreamingAudioMixer.ActiveVoice> voices = new();
            private readonly PriorityQueue<VoiceEvent, (long, int)> pending = new();
            private readonly float[] musicBuffer = new float[checked(chunkSamples * timeline.format.Channels)];
            private int observed;
            internal long Position { get; private set; }

            internal void Advance(Stream music, long end, bool final = false)
            {
                if (end < Position) throw new InvalidDataException("Audio timeline moved backwards");
                lock (timeline.eventsLock)
                {
                    while (observed < timeline.events.Count)
                    {
                        var item = timeline.events[observed++];
                        if (item.Sample < Position)
                            throw new InvalidDataException("Late hitsound in already encoded audio");
                        pending.Enqueue(item, (item.Sample, item.Order));
                    }
                }

                while (Position < end)
                {
                    while (pending.TryPeek(out var voiceEvent, out _) && voiceEvent.Sample <= Position)
                    {
                        pending.Dequeue();
                        switch (voiceEvent.Kind)
                        {
                            case EventKind.Start:
                                voices.Add(voiceEvent.Id, mixer.AddVoice(voiceEvent.Buffer, voiceEvent.Gain, voiceEvent.Rate, voiceEvent.Loop));
                                break;
                            case EventKind.Update:
                                if (voices.TryGetValue(voiceEvent.Id, out var updatedVoice))
                                {
                                    updatedVoice.Gain = voiceEvent.Gain;
                                    updatedVoice.Rate = voiceEvent.Rate;
                                }
                                break;
                            case EventKind.Stop:
                                if (voices.Remove(voiceEvent.Id, out var stoppedVoice))
                                    stoppedVoice.Stopped = true;
                                break;
                        }
                    }

                    // Keep the same chunk boundaries as a full render, including fractional voice offsets
                    long nextEvent = pending.TryPeek(out var next, out _) ? next.Sample : long.MaxValue;
                    long countAvailable = Math.Min(chunkSamples, nextEvent - Position);
                    if (!final && end - Position < countAvailable) break;
                    int count = (int)Math.Min(countAvailable, end - Position);
                    ReadOnlySpan<float> musicSamples = ReadOnlySpan<float>.Empty;
                    if (music != null)
                    {
                        var values = musicBuffer.AsSpan(0, checked(count * format.Channels));
                        music.ReadExactly(MemoryMarshal.AsBytes(values));
                        for (int i = 0; i < values.Length; i++)
                        {
                            if (!BitConverter.IsLittleEndian)
                            {
                                int bits = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(values[i]));
                                values[i] = BitConverter.Int32BitsToSingle(bits);
                            }
                            if (!float.IsFinite(values[i]))
                                throw new InvalidDataException("The rendered music PCM contains a non-finite sample");
                        }
                        musicSamples = values;
                    }
                    write(mixer.MixChunk(count, musicSamples, musicGain));
                    Position += count;
                }
            }
        }

        private static void ValidateSample(long sample)
        {
            if (sample < 0)
                throw new ArgumentOutOfRangeException(nameof(sample));
        }

        private static void ValidateGain(double gain)
        {
            if (!double.IsFinite(gain))
                throw new ArgumentOutOfRangeException(nameof(gain));
        }

        private void ValidateId(int id)
        {
            if (id <= 0 || id > nextVoiceId)
                throw new ArgumentOutOfRangeException(nameof(id));
        }
    }
}
