using System.Text;
using WhisperDesk.Core;
namespace WhisperDesk.Core.Tests;
public sealed class CanonicalWavTests
{
    [Fact]
    public async Task ValidatedHandleRemainsLockedAndStreamsExactCanonicalSamples()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".wav");
        byte[] samples = [0,128,0,0,255,127];
        try
        {
            using (var output = new BinaryWriter(File.Create(path)))
            {
                output.Write(Encoding.ASCII.GetBytes("RIFF")); output.Write(42); output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                output.Write(16); output.Write((short)1); output.Write((short)1); output.Write(16000); output.Write(32000); output.Write((short)2); output.Write((short)16);
                output.Write(Encoding.ASCII.GetBytes("data")); output.Write(6); output.Write(samples);
            }
            await using (var wav = CanonicalWav.Open(path))
            {
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                Assert.Throws<IOException>(() => File.Delete(path));
                using var actual = new MemoryStream();
                await foreach (var frame in wav.Frames()) actual.Write(frame.Span);
                Assert.Equal(samples, actual.ToArray());
                Assert.Equal(3, wav.TotalSamples);
            }
        }
        finally { File.Delete(path); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateFormatOrDataIsRejected(bool duplicateFormat)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".wav");
        try
        {
            using (var data = File.Create(path))
            using (var writer = new BinaryWriter(data))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(0); writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                void Format() { writer.Write(Encoding.ASCII.GetBytes("fmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16); }
                void Audio() { writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(2); writer.Write((short)123); }
                Format(); Audio(); if (duplicateFormat) Format(); else Audio();
                var size = (int)data.Length - 8; data.Position = 4; writer.Write(size);
            }
            Assert.Throws<TranscriptionException>(() => CanonicalWav.Open(path));
        }
        finally { File.Delete(path); }
    }
}
