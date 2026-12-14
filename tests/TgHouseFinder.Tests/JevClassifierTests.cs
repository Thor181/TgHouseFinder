using TgHouseFinder.Llm;

namespace TgHouseFinder.Tests;

public class JevClassifierTests
{
    [Fact]
    public void ParsesMatchingAnswer()
    {
        const string json = """
            {"model":"jev-1.14.0","answers":{
              "is_offer":{"type":"noul","noul":0.97},
              "match":{"type":"noul","noul":0.9},
              "fit":{"type":"score","score":3.6,"confidence":0.7,"legend":{},"probabilities":{}},
              "rooms":{"type":"choice","choice":"1","confidence":0.95,"probabilities":{}}
            },"usage":{"input_tokens":400,"output_tokens":70}}
            """;
        Assert.True(JevClassifier.TryParseResponse(json, out var r));
        Assert.True(r.Match);
        Assert.Equal(90, r.Score);
        Assert.Equal(1, r.Rooms);
        Assert.Null(r.Price);
        Assert.Contains("97%", r.Reason);
    }

    [Fact]
    public void NotAnOfferIsNotAMatchAndScoreCapped()
    {
        const string json = """
            {"answers":{
              "is_offer":{"type":"noul","noul":0.1},
              "match":{"type":"noul","noul":0.8},
              "fit":{"type":"score","score":4},
              "rooms":{"type":"choice","choice":"unknown"}
            }}
            """;
        Assert.True(JevClassifier.TryParseResponse(json, out var r));
        Assert.False(r.Match);
        Assert.True(r.Score < 50);
        Assert.Null(r.Rooms);
    }

    [Fact]
    public void PriceAboveBudgetRejects()
    {
        const string json = """
            {"answers":{
              "is_offer":{"type":"noul","noul":0.99},
              "match":{"type":"noul","noul":0.8},
              "fit":{"type":"score","score":3.5},
              "price":{"type":"choice","choice":"above","confidence":0.9,
                       "probabilities":{"within":0.08,"above":0.9,"unknown":0.02,"no_budget":0}},
              "rooms":{"type":"choice","choice":"1"}
            }}
            """;
        Assert.True(JevClassifier.TryParseResponse(json, out var r));
        Assert.False(r.Match);
        Assert.True(r.Score < 50);
        Assert.StartsWith("Цена выше бюджета", r.Reason);
    }

    [Fact]
    public void PriceWithinBudgetKeepsMatch()
    {
        const string json = """
            {"answers":{
              "is_offer":{"type":"noul","noul":0.99},
              "match":{"type":"noul","noul":0.9},
              "fit":{"type":"score","score":4},
              "price":{"type":"choice","choice":"within","confidence":0.85,
                       "probabilities":{"within":0.85,"above":0.1,"unknown":0.05,"no_budget":0}}
            }}
            """;
        Assert.True(JevClassifier.TryParseResponse(json, out var r));
        Assert.True(r.Match);
        Assert.Equal(100, r.Score);
        Assert.Contains("цена: в бюджете", r.Reason);
    }

    [Theory]
    [InlineData("""{"error":"bad"}""")]
    [InlineData("""{"answers":{"is_offer":{"noul":0.5}}}""")]
    [InlineData("not json")]
    public void RejectsBrokenAnswers(string json) =>
        Assert.False(JevClassifier.TryParseResponse(json, out _));

    [Fact]
    public void RequestContainsCriteriaAndPost()
    {
        var req = JevClassifier.BuildRequest("typesafe/jev", "студия до 40к", "Сдаю студию").ToJsonString();
        Assert.Contains("\"state\":\"Сдаю студию\"", System.Text.RegularExpressions.Regex.Unescape(req));
        Assert.Contains("студия до 40к", System.Text.RegularExpressions.Regex.Unescape(req));
        Assert.Contains("\"type\":\"noul\"", req);
        Assert.Contains("\"type\":\"score\"", req);
        Assert.Contains("\"price\":", req);
    }
}
