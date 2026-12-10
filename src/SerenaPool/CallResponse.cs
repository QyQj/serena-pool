using System.Text;
using ModelContextProtocol.Protocol;

namespace SerenaPool;

internal sealed record CallResponse(string Text, bool Truncated)
{
    private const int MaxUtf8Bytes = 16 * 1024;

    public static CallResponse FromResult(CallToolResult result)
    {
        var blocks = result.Content.OfType<TextContentBlock>().ToArray();
        return FromText(blocks.Length > 0
            ? string.Join('\n', blocks.Select(block => block.Text))
            : result.StructuredContent?.GetRawText() ?? "");
    }

    public static CallResponse FromText(string text)
    {
        if (text.Length <= MaxUtf8Bytes && Encoding.UTF8.GetByteCount(text) <= MaxUtf8Bytes)
            return new(text, false);

        var bytes = 0;
        var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxUtf8Bytes)
                return new(text[..chars], true);
            chars += rune.Utf16SequenceLength;
        }

        return new(text, false);
    }
}
