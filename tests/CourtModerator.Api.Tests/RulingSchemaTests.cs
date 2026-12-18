using System.Text.Json;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests;

/// <summary>
/// The record_ruling tool is sent with strict = true. Strict tool use requires
/// "additionalProperties": false on every object in the schema; without it the API rejects
/// the request and every production message would be Held.
/// </summary>
public sealed class RulingSchemaTests
{
    [Fact]
    public void EveryObjectForbidsAdditionalProperties()
    {
        using var doc = JsonDocument.Parse(AnthropicInvoker.RulingSchemaJson);
        var objects = 0;
        AssertObjectsClosed(doc.RootElement, ref objects);
        Assert.True(objects >= 1);
    }

    [Fact]
    public void SuggestedRewriteIsAnOptionalString()
    {
        using var doc = JsonDocument.Parse(AnthropicInvoker.RulingSchemaJson);
        var root = doc.RootElement;

        var required = root.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "tier", "relevant", "rationale" }, required);
        Assert.Equal("string",
            root.GetProperty("properties").GetProperty("suggested_rewrite").GetProperty("type").GetString());
    }

    [Fact]
    public void QuestionIsAnOptionalClosedObject()
    {
        using var doc = JsonDocument.Parse(AnthropicInvoker.RulingSchemaJson);
        var root = doc.RootElement;
        Assert.DoesNotContain("question",
            root.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        var q = root.GetProperty("properties").GetProperty("question");
        Assert.False(q.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "topic", "about" },
            q.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    private static void AssertObjectsClosed(JsonElement node, ref int objects)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "object")
            {
                objects++;
                Assert.True(node.TryGetProperty("additionalProperties", out var ap),
                    "object schema is missing additionalProperties");
                Assert.Equal(JsonValueKind.False, ap.ValueKind);
            }
            foreach (var p in node.EnumerateObject()) AssertObjectsClosed(p.Value, ref objects);
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in node.EnumerateArray()) AssertObjectsClosed(e, ref objects);
        }
    }
}
