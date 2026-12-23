using System.Buffers.Binary;
using System.IO.Compression;

using RedStar.Agent.Meetings;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>Real Claude Code reading a shared screen, through the same path a meeting uses.</summary>
[Trait(TestCategories.Name, TestCategories.Claude)]
public sealed class MeetingClaudeTests
{
    [ClaudeFact]
    public async Task Claude_SeesTheSharedScreen_AndAnswersInTheNotesFormat()
    {
        var agent = ClaudeCodeAgentFactory.CreateModel(
            new ClaudeCodeAgentOptions { CliPath = ClaudeCli.Path! }, ClaudeCli.Model, MeetingAssistant.Instructions(["Sam"]));
        var lines = new List<TranscriptLine> { new(4, DateTimeOffset.Now, "Dana", "The status colour on this slide is the one we agreed. Sam will tell the press on Monday.") };

        var reply = await new MeetingAssistant(agent, 4000).FindNotesAsync(lines, [new ScreenImage("S2", Green(), "image/png")], CancellationToken.None);

        var notes = new MeetingNotes();
        Assert.True(notes.TryAdd(reply, [4], [2]), reply);
        Assert.Contains("green", notes.Screens[2], StringComparison.OrdinalIgnoreCase); // only the picture says so
        Assert.Contains(notes.Actions, a => a.Who.Contains("Sam") && a.Lines.Contains(4));
    }

    /// <summary>A plain green 64x64 PNG.</summary>
    private static byte[] Green()
    {
        const int size = 64;
        var rows = new byte[size * (1 + size * 3)];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                rows[y * (1 + size * 3) + 1 + x * 3 + 1] = 200;
            }
        }

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", [0, 0, 0, size, 0, 0, 0, size, 8, 2, 0, 0, 0]), .. Chunk("IDAT", packed.ToArray()), .. Chunk("IEND", [])];
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
        var length = new byte[4];
        var check = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(check, Crc(body));
        return [.. length, .. body, .. check];
    }

    private static uint Crc(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
