using System.Text.Json;
using ObsGateway.Purview;
using ObsGateway.Shared;

namespace ObsGateway.Tests;

public sealed class DlpEvaluationTests
{
    [Fact]
    public void Parse_ReadsTheWireContractAndDefaultsClientIp()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "user_id": "user@example.com",
              "content": "synthetic content",
              "activity": "uploadText",
              "conversation_id": "conversation-1",
              "sequence_number": 0
            }
            """);

        var evaluation = DlpEvaluation.Parse(document.RootElement);

        Assert.Equal("user@example.com", evaluation.UserId);
        Assert.Equal("synthetic content", evaluation.Content);
        Assert.Equal(DlpActivities.UploadText, evaluation.Activity);
        Assert.Equal("conversation-1", evaluation.ConversationId);
        Assert.Equal(0, evaluation.SequenceNumber);
        Assert.Equal("127.0.0.1", evaluation.ClientIp);
    }

    [Theory]
    [InlineData("-1", "sequence_number")]
    [InlineData("true", "sequence_number")]
    [InlineData("1.5", "sequence_number")]
    public void Parse_RejectsInvalidSequenceNumbers(string value, string expectedMessage)
    {
        using var document = JsonDocument.Parse(ValidPayload(value, "uploadText"));

        var error = Assert.Throws<ValidationException>(
            () => DlpEvaluation.Parse(document.RootElement));

        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RejectsUnsupportedActivity()
    {
        using var document = JsonDocument.Parse(ValidPayload("0", "deleteText"));

        var error = Assert.Throws<ValidationException>(
            () => DlpEvaluation.Parse(document.RootElement));

        Assert.Equal("activity must be one of: downloadText, uploadText", error.Message);
    }

    [Fact]
    public void Parse_RejectsNonObjectPayload()
    {
        using var document = JsonDocument.Parse("[]");

        var error = Assert.Throws<ValidationException>(
            () => DlpEvaluation.Parse(document.RootElement));

        Assert.Equal("request body must be a JSON object", error.Message);
    }

    private static string ValidPayload(string sequenceNumber, string activity) =>
        $$"""
        {
          "user_id": "user@example.com",
          "content": "synthetic content",
          "activity": "{{activity}}",
          "conversation_id": "conversation-1",
          "sequence_number": {{sequenceNumber}}
        }
        """;
}
