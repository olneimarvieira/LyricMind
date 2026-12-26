using System.Diagnostics;
using AgenteMultimidia.Infrastructure.Audio;

namespace AgenteMultimidia.Core.Tests;

public sealed class AudioReplayTests : IDisposable
{
    private const int Rate = AudioFileLibrary.SampleRate;
    private readonly string _dir = Directory.CreateTempSubdirectory("lyricmind_audio_").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Pause_FreezesPositionAndOutputsSilence()
    {
        AudioReplay replay = new(Ramp(10));
        float[] block = new float[Rate];
        replay.Render(block);
        replay.IsPlaying = false;
        replay.Render(block);

        Assert.All(block, sample => Assert.Equal(0f, sample));
        Assert.Equal(1.0, replay.PositionSeconds, 3);
        Assert.Equal(1.0, replay.PlayedSeconds, 3);

        replay.IsPlaying = true;
        replay.Render(block);
        Assert.Equal(2.0, replay.PositionSeconds, 3);
    }

    [Fact]
    public void Seek_MovesPositionAndNeverMixesAudioFromBeforeTheJump()
    {
        float[] samples = Ramp(10);
        AudioReplay replay = new(samples);
        replay.Render(new float[Rate * 6]);
        replay.Seek(2);
        replay.Render(new float[Rate]);

        float[] window = replay.CopyRecentWindow(Rate * 4, out int version);
        Assert.Equal(samples[(Rate * 2)..(Rate * 3)], window);
        Assert.Equal(1, version);
        Assert.Equal(3.0, replay.PositionSeconds, 3);
        Assert.Equal(7.0, replay.PlayedSeconds, 3);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(99, 10)]
    public void Seek_ClampsToTheAudio(double target, double expected)
    {
        AudioReplay replay = new(Ramp(10));
        replay.Seek(target);
        Assert.Equal(expected, replay.PositionSeconds, 3);
        Assert.Equal(expected >= 10, replay.HasEnded);
    }

    [Fact]
    public async Task Import_ConvertsStereo44kToMono16kWithoutChangingPitchOrDuration()
    {
        string source = Path.Combine(_dir, "Louvor é bom.wav");
        WriteStereoTone(source, seconds: 3, frequency: 440);
        string library = Path.Combine(_dir, "biblioteca");

        string first = await AudioFileLibrary.ImportAsync(source, library);
        string second = await AudioFileLibrary.ImportAsync(source, library);

        Assert.Equal("Louvor é bom.wav", Path.GetFileName(first));
        Assert.Equal("Louvor é bom (2).wav", Path.GetFileName(second));
        Assert.Equal(2, Directory.GetFiles(library).Length);
        Assert.Equal(3.0, AudioFileLibrary.ReadWavDurationSeconds(first), 1);
        AssertTone(await AudioFileLibrary.LoadAsync(first), 3, 440);
        Assert.True(AudioFileLibrary.IsInLibrary(first, library));
        Assert.False(AudioFileLibrary.IsInLibrary(source, library));
    }

    [Theory]
    [InlineData("m4a", "m4af", "aac")]
    [InlineData("flac", "flac", "flac")]
    public async Task Import_ReadsCompressedFormats(string extension, string container, string codec)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string wav = Path.Combine(_dir, "tom.wav");
        string compressed = Path.Combine(_dir, $"tom.{extension}");
        WriteStereoTone(wav, seconds: 3, frequency: 440);
        using Process process = Process.Start("/usr/bin/afconvert", ["-f", container, "-d", codec, wav, compressed])!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);

        AssertTone(await AudioFileLibrary.LoadAsync(await AudioFileLibrary.ImportAsync(compressed, _dir)), 3, 440);
    }

    [Fact]
    public async Task Import_InvalidFile_FailsAndLeavesNothingBehind()
    {
        string library = Path.Combine(_dir, "biblioteca");
        string broken = Path.Combine(_dir, "quebrado.mp3");
        await File.WriteAllTextAsync(broken, "isto não é áudio");

        await Assert.ThrowsAnyAsync<Exception>(() => AudioFileLibrary.ImportAsync(broken, library));
        await Assert.ThrowsAsync<NotSupportedException>(() => AudioFileLibrary.ImportAsync(Path.Combine(_dir, "a.txt"), library));
        Assert.False(Directory.Exists(library) && Directory.EnumerateFileSystemEntries(library).Any());
        Assert.Equal(0, AudioFileLibrary.ReadWavDurationSeconds(broken));
    }

    private static float[] Ramp(int seconds) =>
        Enumerable.Range(1, Rate * seconds).Select(i => i / (float)(Rate * seconds)).ToArray();

    private static void AssertTone(float[] samples, double seconds, double frequency)
    {
        Assert.InRange(samples.Length / (double)Rate, seconds - 0.15, seconds + 0.15);
        float[] middle = samples[Rate..(Rate * 2)];
        int crossings = middle.Zip(middle.Skip(1)).Count(pair => pair.First < 0 && pair.Second >= 0);
        Assert.InRange(crossings, frequency - 5, frequency + 5);
        Assert.InRange(middle.Max(), 0.3f, 0.7f);
    }

    private static void WriteStereoTone(string path, int seconds, double frequency)
    {
        const int rate = 44100;
        int dataSize = rate * seconds * 4;
        using BinaryWriter writer = new(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        for (int i = 0; i < rate * seconds; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * frequency * i / rate) * 16000);
            writer.Write(value);
            writer.Write(value);
        }
    }
}
