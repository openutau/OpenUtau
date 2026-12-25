using System;
using System.IO;
using System.Text;

namespace OpenUtau.Core.VoiceCreator {
    /// <summary>Mono audio in memory, read from and written to RIFF wav.</summary>
    public class WavAudio {
        public float[] Samples { get; }
        public int SampleRate { get; }
        public double DurationMs => Samples.Length * 1000.0 / SampleRate;

        public WavAudio(float[] samples, int sampleRate) {
            if (sampleRate <= 0) {
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            }
            Samples = samples;
            SampleRate = sampleRate;
        }

        public int MsToSample(double ms) => Math.Clamp((int)Math.Round(ms * SampleRate / 1000.0), 0, Samples.Length);

        public WavAudio Slice(double startMs, double endMs) {
            int start = MsToSample(startMs);
            int end = Math.Max(start, MsToSample(endMs));
            return new WavAudio(Samples.AsSpan(start, end - start).ToArray(), SampleRate);
        }

        public static WavAudio Load(string path) {
            using var stream = File.OpenRead(path);
            return Load(stream);
        }

        /// <summary>Reads 8/16/24/32-bit PCM or 32-bit float. Channels are averaged.</summary>
        public static WavAudio Load(Stream stream) {
            using var reader = new BinaryReader(stream, Encoding.ASCII, true);
            if (new string(reader.ReadChars(4)) != "RIFF") {
                throw new InvalidDataException("Not a wav file.");
            }
            reader.ReadUInt32();
            if (new string(reader.ReadChars(4)) != "WAVE") {
                throw new InvalidDataException("Not a wav file.");
            }
            int format = 0, channels = 0, rate = 0, bits = 0;
            while (stream.Position + 8 <= stream.Length) {
                string id = new string(reader.ReadChars(4));
                long size = reader.ReadUInt32();
                long next = stream.Position + size + (size & 1);
                if (id == "fmt ") {
                    format = reader.ReadUInt16();
                    channels = reader.ReadUInt16();
                    rate = reader.ReadInt32();
                    reader.ReadInt32();
                    reader.ReadUInt16();
                    bits = reader.ReadUInt16();
                    if (format == 0xFFFE && size >= 40) { // WAVE_FORMAT_EXTENSIBLE
                        reader.ReadBytes(8);
                        format = reader.ReadUInt16();
                    }
                } else if (id == "data") {
                    bool isFloat = format == 3 && bits == 32;
                    bool isPcm = format == 1 && (bits == 8 || bits == 16 || bits == 24 || bits == 32);
                    if (channels < 1 || rate <= 0 || !(isFloat || isPcm)) {
                        throw new InvalidDataException($"Unsupported wav format {format}, {bits} bit.");
                    }
                    int width = bits / 8;
                    var data = reader.ReadBytes((int)Math.Min(size, stream.Length - stream.Position));
                    var samples = new float[data.Length / (width * channels)];
                    for (int i = 0; i < samples.Length; i++) {
                        float sum = 0;
                        for (int c = 0; c < channels; c++) {
                            int p = (i * channels + c) * width;
                            if (isFloat) {
                                sum += BitConverter.ToSingle(data, p);
                            } else if (bits == 8) {
                                sum += (data[p] - 128) / 128f;
                            } else if (bits == 16) {
                                sum += BitConverter.ToInt16(data, p) / 32768f;
                            } else if (bits == 24) {
                                sum += ((data[p] << 8 | data[p + 1] << 16 | data[p + 2] << 24) >> 8) / 8388608f;
                            } else {
                                sum += BitConverter.ToInt32(data, p) / 2147483648f;
                            }
                        }
                        samples[i] = sum / channels;
                    }
                    return new WavAudio(samples, rate);
                }
                stream.Position = Math.Min(next, stream.Length);
            }
            throw new InvalidDataException("Wav file has no audio data.");
        }

        /// <summary>Writes 16-bit mono PCM, the format UTAU resamplers expect.</summary>
        public void Save(string path) {
            using var writer = new BinaryWriter(File.Create(path));
            int bytes = Samples.Length * 2;
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + bytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(SampleRate);
            writer.Write(SampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(bytes);
            foreach (var s in Samples) {
                writer.Write((short)Math.Clamp((int)Math.Round(s * 32768f), short.MinValue, short.MaxValue));
            }
        }
    }
}
