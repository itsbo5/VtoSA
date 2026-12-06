using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace GTA5toMTA.Core.AssettoCorsa
{
    public sealed class FsbSampleInfo
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public int Channels { get; set; }
        public int Frequency { get; set; }
        public long DataOffset { get; set; }
        public long DataLength { get; set; }
        public long SampleCount { get; set; }
        public double DurationSec => Frequency > 0 ? (double)SampleCount / Frequency : 0;
    }

    /// <summary>
    /// Extracts vehicle sound clips from Assetto Corsa FMOD Studio .bank / FSB5 archives into
    /// compact .ogg (via ffmpeg when available) or .wav files usable in MTA:SA resources.
    /// </summary>
    public static class FmodBankExtractor
    {
        private static readonly int[] FsbFrequencies =
        {
            4000, 8000, 11000, 11025, 16000, 22050, 24000, 32000, 44100, 48000, 96000
        };

        public static string FindBankFile(string inputDir)
        {
            if (string.IsNullOrWhiteSpace(inputDir) || !Directory.Exists(inputDir))
                return null;
            var all = Directory.EnumerateFiles(inputDir, "*.bank", SearchOption.AllDirectories).ToList();
            if (all.Count == 0) return null;

            bool IsCommon(string p)
            {
                string fn = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                return fn == "common" || fn == "showroom" || fn.Contains("master");
            }

            return all.Where(p => !IsCommon(p)).OrderByDescending(p => new FileInfo(p).Length).FirstOrDefault()
                   ?? all.OrderByDescending(p => new FileInfo(p).Length).FirstOrDefault();
        }

        public static Dictionary<string, string> ExtractRoleSoundsToDirectory(
            string bankPath,
            string outputRoot,
            string assetPrefix,
            List<string> logs,
            List<string> warnings)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(bankPath) || !File.Exists(bankPath))
                return result;

            byte[] bankBytes = File.ReadAllBytes(bankPath);
            if (!TryParseFsb5(bankBytes, out int fsbOff, out int mode, out int dataBase, out int dtSz, out var samples))
            {
                warnings?.Add($"Sound bank '{Path.GetFileName(bankPath)}' has no readable FSB5 audio table.");
                return result;
            }

            // Supported uncompressed PCM modes in pure C#: 1=PCM8, 2=PCM16, 3=PCM24, 4=PCM32, 5=PCMFloat
            bool isPcm = mode >= 1 && mode <= 5;
            if (!isPcm)
            {
                warnings?.Add($"Sound bank '{Path.GetFileName(bankPath)}' uses FSB5 codec mode {mode} (only PCM banks 1..5 are currently decoded directly).");
                return result;
            }

            var selected = SelectRoleSamples(samples);
            if (selected.Count == 0)
            {
                warnings?.Add($"Sound bank '{Path.GetFileName(bankPath)}' contained {samples.Count} samples, none matched vehicle audio roles.");
                return result;
            }

            string sfxDir = Path.Combine(outputRoot, "sfx");
            Directory.CreateDirectory(sfxDir);
            bool hasFfmpeg = IsFfmpegAvailable();

            foreach (var (role, sample) in selected)
            {
                try
                {
                    long absStart = dataBase + sample.DataOffset;
                    long maxLen = Math.Max(0, Math.Min(sample.DataLength, bankBytes.Length - absStart));
                    if (absStart < dataBase || maxLen <= 0) continue;

                    // Preserve exact SampleCount frames (never include trailing 32-byte alignment padding in loops!)
                    int bitsPerSample = mode switch { 1 => 8, 2 => 16, 3 => 24, 4 => 32, 5 => 32, _ => 16 };
                    int bytesPerFrame = Math.Max(1, sample.Channels * (bitsPerSample / 8));
                    long exactFrames = sample.SampleCount > 0 ? sample.SampleCount * (long)bytesPerFrame : maxLen;
                    double maxSec = role.StartsWith("engine_", StringComparison.Ordinal) || role == "horn" ? 8.0 : 4.5;
                    long maxFrames = (long)(sample.Frequency * maxSec);
                    long bytesToWrite = Math.Min(Math.Min(maxLen, exactFrames), maxFrames * bytesPerFrame);
                    bytesToWrite -= bytesToWrite % bytesPerFrame;
                    if (bytesToWrite <= bytesPerFrame * 100) continue;

                    byte[] wavBytes = BuildWavBytes(bankBytes, (int)absStart, (int)bytesToWrite, sample.Channels, sample.Frequency, bitsPerSample, isFloat: mode == 5);
                    if (mode == 2 && role.StartsWith("engine_", StringComparison.Ordinal))
                        NormalizeWavPcm16Headroom(wavBytes, targetPeak: 0.72f, maxGain: 3.2f);
                    string safeBase = $"{assetPrefix}_{role}";

                    if (hasFfmpeg)
                    {
                        string tmpWav = Path.Combine(sfxDir, safeBase + ".tmp.wav");
                        string outOgg = Path.Combine(sfxDir, safeBase + ".ogg");
                        File.WriteAllBytes(tmpWav, wavBytes);
                        bool trimOneShotFx = role == "turbo" || role == "backfire";
                        bool encoded = TryEncodeOggWithFfmpeg(tmpWav, outOgg, trimOneShotFx);
                        try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
                        if (encoded && File.Exists(outOgg))
                        {
                            result[role] = $"sfx/{safeBase}.ogg";
                            continue;
                        }
                    }

                    string outWav = Path.Combine(sfxDir, safeBase + ".wav");
                    File.WriteAllBytes(outWav, wavBytes);
                    result[role] = $"sfx/{safeBase}.wav";
                }
                catch (Exception ex)
                {
                    warnings?.Add($"Failed extracting '{role}' ({sample.Name}): {ex.Message}");
                }
            }

            if (result.Count > 0)
            {
                long totalKb = result.Values.Sum(rel => new FileInfo(Path.Combine(outputRoot, rel)).Length) / 1024;
                logs?.Add($"Assetto Corsa SFX: extracted {result.Count} sound clip(s) from '{Path.GetFileName(bankPath)}' ({totalKb} KB total{(hasFfmpeg ? ", Ogg Vorbis" : ", WAV")}).");
            }

            return result;
        }

        public static bool TryParseFsb5(
            byte[] bankBytes,
            out int fsbOffset,
            out int mode,
            out int dataBase,
            out int dataSize,
            out List<FsbSampleInfo> samples)
        {
            fsbOffset = -1;
            mode = 0;
            dataBase = 0;
            dataSize = 0;
            samples = new List<FsbSampleInfo>();

            if (bankBytes == null || bankBytes.Length < 64) return false;

            for (int i = 0; i <= bankBytes.Length - 64; i++)
            {
                if (bankBytes[i] == (byte)'F' && bankBytes[i + 1] == (byte)'S' &&
                    bankBytes[i + 2] == (byte)'B' && bankBytes[i + 3] == (byte)'5')
                {
                    int v = BitConverter.ToInt32(bankBytes, i + 4);
                    int n = BitConverter.ToInt32(bankBytes, i + 8);
                    int sh = BitConverter.ToInt32(bankBytes, i + 12);
                    int dt = BitConverter.ToInt32(bankBytes, i + 20);
                    if ((v == 0 || v == 1) && n > 0 && n < 50000 && sh >= 0 && dt > 0)
                    {
                        fsbOffset = i;
                        break;
                    }
                }
            }
            if (fsbOffset < 0) return false;

            int ver = BitConverter.ToInt32(bankBytes, fsbOffset + 4);
            int numSamples = BitConverter.ToInt32(bankBytes, fsbOffset + 8);
            int shSz = BitConverter.ToInt32(bankBytes, fsbOffset + 12);
            int nmSz = BitConverter.ToInt32(bankBytes, fsbOffset + 16);
            dataSize = BitConverter.ToInt32(bankBytes, fsbOffset + 20);
            mode = BitConverter.ToInt32(bankBytes, fsbOffset + 24);

            int hdrSize = ver == 0 ? 64 : 60;
            int shBase = fsbOffset + hdrSize;
            int nmBase = shBase + shSz;
            dataBase = nmBase + nmSz;
            if (dataBase > bankBytes.Length) return false;

            int pos = shBase;
            for (int i = 0; i < numSamples && pos + 8 <= nmBase; i++)
            {
                ulong bits = BitConverter.ToUInt64(bankBytes, pos);
                pos += 8;

                bool nextChunk = (bits & 1) != 0;
                int freqIdx = (int)((bits >> 1) & 0xF);
                int chBits = (int)((bits >> 5) & 0x3);
                int ch = chBits == 0 ? 1 : chBits == 1 ? 2 : chBits == 2 ? 6 : 8;
                long dataOff = (long)(((bits >> 7) & 0x7FFFFFF) * 32);
                long sampleCount = (long)((bits >> 34) & 0x3FFFFFFF);
                int freq = freqIdx < FsbFrequencies.Length ? FsbFrequencies[freqIdx] : 44100;

                while (nextChunk && pos + 4 <= nmBase)
                {
                    uint chInfo = BitConverter.ToUInt32(bankBytes, pos);
                    pos += 4;
                    nextChunk = (chInfo & 1) != 0;
                    int chSz = (int)((chInfo >> 1) & 0xFFFFFF);
                    int chType = (int)((chInfo >> 25) & 0x7F);
                    if (chType == 1 && chSz >= 1 && pos < nmBase) ch = Math.Max(1, (int)bankBytes[pos]);
                    else if (chType == 2 && chSz >= 4 && pos + 4 <= nmBase) freq = BitConverter.ToInt32(bankBytes, pos);
                    pos += chSz;
                }

                string name = $"sample_{i}";
                if (nmSz > 0 && nmBase + (i + 1) * 4 <= dataBase)
                {
                    int strOff = BitConverter.ToInt32(bankBytes, nmBase + i * 4);
                    int absOff = nmBase + strOff;
                    if (absOff >= nmBase && absOff < dataBase)
                    {
                        int end = absOff;
                        while (end < dataBase && bankBytes[end] != 0) end++;
                        if (end > absOff)
                            name = Encoding.UTF8.GetString(bankBytes, absOff, end - absOff);
                    }
                }

                samples.Add(new FsbSampleInfo
                {
                    Index = i,
                    Name = name,
                    Channels = ch,
                    Frequency = freq,
                    DataOffset = dataOff,
                    SampleCount = sampleCount
                });
            }

            // Compute exact dataLength per sample from sorted offsets
            var byOff = samples.OrderBy(s => s.DataOffset).ToList();
            for (int i = 0; i < byOff.Count; i++)
            {
                long nextOff = (i + 1 < byOff.Count) ? byOff[i + 1].DataOffset : dataSize;
                byOff[i].DataLength = Math.Max(0, nextOff - byOff[i].DataOffset);
            }

            return samples.Count > 0;
        }

        public static List<(string Role, FsbSampleInfo Sample)> SelectRoleSamples(IReadOnlyList<FsbSampleInfo> samples)
        {
            var picked = new List<(string Role, FsbSampleInfo Sample)>();
            if (samples == null || samples.Count == 0) return picked;

            var valid = samples.Where(s => s.DataLength > 512 && s.DurationSec >= 0.08).ToList();
            if (valid.Count == 0) return picked;

            var usedIdx = new HashSet<int>();
            FsbSampleInfo PickBest(params string[] keywords)
            {
                foreach (var kw in keywords)
                {
                    var hit = valid.FirstOrDefault(s =>
                        !usedIdx.Contains(s.Index) &&
                        s.Name.Contains(kw, StringComparison.OrdinalIgnoreCase));
                    if (hit != null)
                    {
                        usedIdx.Add(hit.Index);
                        return hit;
                    }
                }
                return null;
            }

            void AddIf(string role, FsbSampleInfo s) { if (s != null) picked.Add((role, s)); }

            AddIf("engine_idle", PickBest("idle", "_ral", "01loop", "pot2_insert 1 ", "adm2_insert 1 ", "rev2_insert 1 "));
            // Handle trailing-digit "Insert 1" exact ending if not already picked
            if (!picked.Any(p => p.Role == "engine_idle"))
            {
                var exact1 = valid.FirstOrDefault(s => !usedIdx.Contains(s.Index) && s.Name.EndsWith("Insert 1", StringComparison.OrdinalIgnoreCase));
                if (exact1 != null) { usedIdx.Add(exact1.Index); picked.Add(("engine_idle", exact1)); }
            }

            AddIf("engine_low", PickBest("04loop", "03loop", "05loop", "insert 4", "insert 3", "low", "acc_02", "acc_03"));
            AddIf("engine_mid", PickBest("08loop", "09loop", "10loop", "insert 8", "insert 7", "insert 6", "mid"));
            AddIf("engine_high", PickBest("14loop", "15loop", "16loop", "insert 12", "insert 13", "insert 11", "high", "redline", "max"));
            AddIf("turbo", PickBest("flutter", "bov", "blowoff", "turbo", "spool", "waste"));
            AddIf("backfire", PickBest("backfire", "pet 4", "pet 9", "pet", "bang", "pop"));
            AddIf("gear", PickBest("gear_up", "gear_dn", "shift", "gear"));
            AddIf("horn", PickBest("horn", "claxon"));

            // Ensure at least a base engine sound if named unconventionally
            if (!picked.Any(p => p.Role.StartsWith("engine_", StringComparison.Ordinal)))
            {
                var fallback = valid.Where(s => !usedIdx.Contains(s.Index)).OrderByDescending(s => s.DurationSec).FirstOrDefault();
                if (fallback != null) picked.Add(("engine_idle", fallback));
            }

            return picked;
        }

        private static byte[] BuildWavBytes(byte[] src, int offset, int length, int channels, int sampleRate, int bitsPerSample, bool isFloat)
        {
            using var ms = new MemoryStream(44 + length);
            using var bw = new BinaryWriter(ms, Encoding.ASCII);
            short audioFormat = isFloat ? (short)3 : (short)1;
            short blockAlign = (short)(channels * (bitsPerSample / 8));
            int byteRate = sampleRate * blockAlign;

            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + length);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write(audioFormat);
            bw.Write((short)channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write((short)bitsPerSample);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(length);
            bw.Write(src, offset, length);
            bw.Flush();
            return ms.ToArray();
        }

        private static bool IsFfmpegAvailable()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return p != null && p.WaitForExit(3000) && p.ExitCode == 0;
            }
            catch { return false; }
        }

        private static void NormalizeWavPcm16Headroom(byte[] wavBytes, float targetPeak, float maxGain)
        {
            if (wavBytes == null || wavBytes.Length <= 46) return;
            int peak = 0;
            for (int i = 44; i + 1 < wavBytes.Length; i += 2)
            {
                short s = (short)(wavBytes[i] | (wavBytes[i + 1] << 8));
                int a = s == short.MinValue ? 32767 : Math.Abs((int)s);
                if (a > peak) peak = a;
            }
            if (peak < 16) return;
            float desired = targetPeak * 32767f;
            float gain = Math.Min(maxGain, desired / peak);
            if (gain <= 1.05f) return;
            for (int i = 44; i + 1 < wavBytes.Length; i += 2)
            {
                short s = (short)(wavBytes[i] | (wavBytes[i + 1] << 8));
                int v = (int)Math.Round(s * gain);
                if (v > 32767) v = 32767;
                else if (v < -32768) v = -32768;
                wavBytes[i] = (byte)(v & 0xFF);
                wavBytes[i + 1] = (byte)((v >> 8) & 0xFF);
            }
        }

        private static bool TryEncodeOggWithFfmpeg(string inWav, string outOgg, bool trimOneShotFx)
        {
            try
            {
                string filter = trimOneShotFx
                    ? "-af \"silenceremove=start_periods=1:start_silence=0.03:start_threshold=-40dB,atrim=0:1.8,afade=t=out:st=1.45:d=0.35\""
                    : "";
                using var p = Process.Start(new ProcessStartInfo("ffmpeg",
                    $"-y -loglevel error -i \"{inWav}\" {filter} -ac 1 -ar 44100 -c:a libvorbis -q:a 5 \"{outOgg}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return p != null && p.WaitForExit(15000) && p.ExitCode == 0;
            }
            catch { return false; }
        }
    }
}
