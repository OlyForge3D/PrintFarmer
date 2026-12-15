using System.Diagnostics;
using Farm.Web.Api.Startup;

namespace Farm.Web.Api.Tests.Startup;

/// <summary>
/// go2rtc stream registration carries the camera source URL, credentials included, in the
/// <c>src</c> query parameter; it must not reach trace tags.
/// </summary>
public sealed class TelemetryGo2RtcRedactionTests
{
    private const string Secret = "hunter2";

    [Fact]
    public void RedactGo2RtcActivity_RemovesQueryFromStreamRegistrationSpan()
    {
        var uri = new Uri($"http://go2rtc:1984/api/streams?name=cam&src=rtsp%3A%2F%2Fviewer%3A{Secret}%40camera.example%2Flive");
        using Activity activity = BuildLeakyActivity(uri);

        TelemetryStartup.RedactGo2RtcActivity(activity, uri);

        activity.GetTagItem("url.full").Should().Be("http://go2rtc:1984/api/streams");
        activity.GetTagItem("http.url").Should().Be("http://go2rtc:1984/api/streams");
        activity.GetTagItem("url.query").Should().BeNull();
        activity.GetTagItem("http.request.query").Should().BeNull();
        activity.TagObjects.Select(tag => tag.Value?.ToString() ?? string.Empty).Should().NotContain(value => value.Contains(Secret));
    }

    [Fact]
    public void RedactGo2RtcActivity_LeavesOtherRequestsUntouched()
    {
        var uri = new Uri("http://go2rtc:1984/api/frame.jpeg?src=cam");
        using Activity activity = BuildLeakyActivity(uri);

        TelemetryStartup.RedactGo2RtcActivity(activity, uri);

        activity.GetTagItem("url.full").Should().Be(uri.ToString());
        activity.GetTagItem("url.query").Should().Be(uri.Query);
    }

    private static Activity BuildLeakyActivity(Uri uri)
    {
        var activity = new Activity("go2rtc-test");
        _ = activity.Start();
        _ = activity.SetTag("url.full", uri.ToString());
        _ = activity.SetTag("http.url", uri.ToString());
        _ = activity.SetTag("url.query", uri.Query);
        _ = activity.SetTag("http.request.query", uri.Query);
        return activity;
    }
}
