using TgHouseFinder.Llm;

namespace TgHouseFinder.Tests;

public class JsonExtractorTests
{
    [Fact]
    public void ParsesPlainJson()
    {
        Assert.True(JsonExtractor.TryParse(
            """{"match": true, "score": 85, "reason": "ok", "price": 35000, "rooms": 1, "district": "Сокол"}""", out var r));
        Assert.Equal(new ClassificationResult(true, 85, "ok", 35000, 1, "Сокол"), r);
    }

    [Fact]
    public void ParsesFencedJsonWithTextAround()
    {
        var raw = "Вот ответ:\n```json\n{\"match\": false, \"score\": 10, \"reason\": \"агентство {комиссия}\"}\n```\nГотово.";
        Assert.True(JsonExtractor.TryParse(raw, out var r));
        Assert.False(r.Match);
        Assert.Equal(10, r.Score);
        Assert.Equal("агентство {комиссия}", r.Reason);
        Assert.Null(r.Price);
    }

    [Fact]
    public void AcceptsStringlyTypedValues()
    {
        Assert.True(JsonExtractor.TryParse(
            """{"Match": "да", "score": "90", "reason": "x", "price": "40 000 руб", "rooms": null}""", out var r));
        Assert.True(r.Match);
        Assert.Equal(90, r.Score);
        Assert.Equal(40000, r.Price);
        Assert.Null(r.Rooms);
    }

    [Fact]
    public void ClampsScoreAndDefaultsWhenMissing()
    {
        Assert.True(JsonExtractor.TryParse("""{"match": true, "score": 150}""", out var r1));
        Assert.Equal(100, r1.Score);

        Assert.True(JsonExtractor.TryParse("""{"match": false}""", out var r2));
        Assert.Equal(0, r2.Score);
        Assert.Equal("", r2.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("не знаю")]
    [InlineData("{\"score\": 50}")]        // no match field
    [InlineData("{\"match\": \"maybe\"}")]
    [InlineData("{\"match\": true")]       // unbalanced
    public void RejectsUnusableAnswers(string? raw) =>
        Assert.False(JsonExtractor.TryParse(raw, out _));
}
