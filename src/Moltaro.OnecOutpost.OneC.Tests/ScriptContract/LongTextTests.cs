using System.Text.Json;
using Moltaro.OnecOutpost.OneC.Tests.Workers;

namespace Moltaro.OnecOutpost.OneC.Tests.ScriptContract;

// A long text keeps every rule of a short one: its size, its surrogate pairs, the refusal or the replacement of U+0000
// and of a lone surrogate, and the place where it is trimmed (concept rule 5, §8 of docs/protocol.md). The executor reads
// a text in pieces of 4000 characters, so the tests move a character over that border. RunAsync holds every outcome to
// the size the executor measured.
public sealed class LongTextTests
{
    private const string Pair = "\U0001F600";

    // The letter A as an expression of 1C.
    private const string Letter = "\"A\"";

    // How many letters stand before the character that the tests move over the border.
    private static readonly int[] LettersBefore = [3997, 3998, 3999, 4000, 4001, 7998, 7999, 8000];

    // A script whose answer is long, and the number of characters of the strings it returns. While one CharCode took the
    // longer, the longer the text, each of them ran for minutes, past the deadline of a line.
    public static TheoryData<string, int> LongAnswers => new()
    {
        { TextOf(Letter, 600_000) + "Result = Text;", 600_000 },
        {
            TextOf(Letter, 200) + """
            Result = New Array;
            For Number = 1 To 3000 Do
                Result.Add(Text);
            EndDo;
            """,
            600_000
        },
        // Three bytes a character: 16,500,000 bytes, near the limit of 16 MiB.
        { TextOf("Char(8364)", 5_500_000) + "Result = Text;", 5_500_000 },
    };

    [Theory]
    [MemberData(nameof(LongAnswers))]
    public async Task A_long_answer_is_measured_within_the_deadline(string script, int characters)
    {
        await using WorkerProcess reader = await LabWorkers.TestBaseReadAsync();

        OutcomeLine read = await reader.RunAsync(script);

        Assert.True(read.Kind == "succeeded", $"{read.Kind} {read.Code}");
        int received = read.Result.ValueKind == JsonValueKind.Array
            ? read.Result.EnumerateArray().Sum(row => row.GetString()!.Length)
            : read.Result.GetString()!.Length;
        Assert.Equal(characters, received);
    }

    [Fact]
    public async Task A_surrogate_pair_anywhere_in_a_long_text_arrives_whole()
    {
        await using WorkerProcess reader = await LabWorkers.TestBaseReadAsync();

        foreach (int letters in LettersBefore)
        {
            OutcomeLine read = await reader.RunAsync(
                TextOf(Letter, letters) + """
                Text = Text + Char(55357) + Char(56832) + "B";
                Message(Text);
                Result = Text;
                """);

            string expected = new string('A', letters) + Pair + "B";
            read.AssertIs("succeeded", null);
            Assert.Equal(expected, read.Result.GetString());
            Assert.Equal([expected], read.Messages);
        }
    }

    // Char(0), and the high and the low surrogate of U+1F600, each without the other.
    [Theory]
    [InlineData(0)]
    [InlineData(55357)]
    [InlineData(56832)]
    public async Task U0000_or_a_lone_surrogate_anywhere_in_a_long_text_fails_a_result_and_is_replaced_in_a_message(int code)
    {
        await using WorkerProcess reader = await LabWorkers.TestBaseReadAsync();

        foreach (int letters in LettersBefore)
        {
            OutcomeLine read = await reader.RunAsync(
                TextOf(Letter, letters) + $"""
                Text = Text + Char({code}) + "B";
                Message(Text);
                Result = Text;
                """);

            read.AssertIs("failed", "result-type");
            Assert.Equal([new string('A', letters) + "\uFFFDB"], read.Messages);
        }
    }

    [Fact]
    public async Task A_high_surrogate_at_the_end_of_a_long_text_fails_a_result()
    {
        await using WorkerProcess reader = await LabWorkers.TestBaseReadAsync();

        foreach (int letters in LettersBefore)
        {
            OutcomeLine read = await reader.RunAsync(TextOf(Letter, letters) + "Result = Text + Char(55357);");

            read.AssertIs("failed", "result-type");
        }
    }

    // 4000 pairs are 16,000 bytes, and the limits cut them after some 2200 pairs, beyond the first 4000 characters. The
    // letter before them puts a pair on the border of two pieces. Four limits in a row move the cut over the four bytes of
    // a pair, so nothing but a pair that does not fit is left out.
    [Fact]
    public async Task A_long_message_is_trimmed_to_its_limit_and_never_inside_a_surrogate_pair()
    {
        await using WorkerProcess reader = await LabWorkers.TestBaseReadAsync();
        string whole = "A" + string.Concat(Enumerable.Repeat(Pair, 4000));

        for (long limit = 9000; limit <= 9003; limit++)
        {
            OutcomeLine read = await reader.RunAsync(
                TextOf("Char(55357) + Char(56832)", 8000) + "Message(\"A\" + Text);",
                outcomeLimit: limit);

            read.AssertIs("succeeded", null);
            Assert.True(read.MessagesTrimmed);
            Assert.InRange(read.Size, limit - 4, limit);

            string text = Assert.Single(read.Messages);
            Assert.InRange(text.Length, 4001, whole.Length - 1);
            Assert.True(text.Length % 2 == 1 && whole.StartsWith(text, StringComparison.Ordinal), "The cut is inside a pair.");
        }
    }

    // Statements that set Text to the string of an expression of 1C, repeated up to the number of characters.
    private static string TextOf(string expression, int characters)
    {
        return $"""
            Text = {expression};
            While StrLen(Text) < {characters} Do
                Text = Text + Text;
            EndDo;
            Text = Left(Text, {characters});

            """;
    }
}
