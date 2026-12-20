using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Infrastructure;
using Farm.Infrastructure.Services.Queue;
using Farm.Modules.PrintQueue.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.PrintQueue.Tests.Controllers;

public sealed class JobControlResponseTests
{
    // Matches the controller serializer configured in ControllerStartup.
    private static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public void AcceptedJobControl_SerializesCamelCaseCompletionHandle()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        var result = new OperatorControlResult(200, "accepted", Completion: new ControlCompletionHandle(printerId, "opaque-ref"));

        JsonElement body = Serialize(result.ToJobResponse(jobId));

        Assert.Equal("accepted", body.GetProperty("status").GetString());
        JsonElement completion = body.GetProperty("completion");
        Assert.Equal(printerId, completion.GetProperty("printerId").GetGuid());
        Assert.Equal("opaque-ref", completion.GetProperty("ref").GetString());
    }

    [Theory]
    [InlineData(200)]
    [InlineData(502)]
    [InlineData(503)]
    public void JobControlWithoutHandle_OmitsCompletion(int statusCode)
    {
        JsonElement body = Serialize(new OperatorControlResult(statusCode, "message").ToJobResponse(Guid.NewGuid()));

        Assert.False(body.TryGetProperty("completion", out _));
    }

    private static JsonElement Serialize(ObjectResult response) =>
        JsonSerializer.SerializeToElement(response.Value, ApiJson);
}
