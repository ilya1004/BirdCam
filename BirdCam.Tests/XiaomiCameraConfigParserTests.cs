using BirdCam.Infrastructure.Go2Rtc;

namespace BirdCam.Tests;

public sealed class XiaomiCameraConfigParserTests
{
    private const string Yaml = """
        xiaomi:
          "6903546077": V1:secret-token
        streams:
          c200:
            - xiaomi://6903546077:de@192.168.1.4?did=1152076530&model=chuangmi.camera.046c04&subtype=3
          other:
            - rtsp://127.0.0.1:8554/test
        """;

    [Fact]
    public void FindStream_ReturnsCurrentCamera()
    {
        var stream = XiaomiCameraConfigParser.FindStream(Yaml, "c200");

        Assert.NotNull(stream);
        Assert.Equal("192.168.1.4", stream.Host);
        Assert.Equal("1152076530", stream.Did);
        Assert.Equal("chuangmi.camera.046c04", stream.Model);
        Assert.Equal("de", stream.Region);
    }

    [Fact]
    public void ReplaceHost_KeepsCredentialsAndQuery()
    {
        const string url = "xiaomi://6903546077:de@192.168.1.4?did=1152076530&model=chuan";

        var updated = XiaomiCameraConfigParser.ReplaceHost(url, "192.168.1.5");

        Assert.Equal("xiaomi://6903546077:de@192.168.1.5?did=1152076530&model=chuan", updated);
    }

    [Fact]
    public void SelectCameraHost_PrefersMatchingDid()
    {
        const string json = """
            {
              "sources": [
                {"name":"Other","url":"xiaomi://u:de@192.168.1.2?did=111&model=other"},
                {"name":"C200","url":"xiaomi://u:de@192.168.1.5?did=1152076530&model=chuangmi.camera.046c04"}
              ]
            }
            """;

        var host = XiaomiCameraConfigParser.SelectCameraHost(json, "1152076530", "chuangmi.camera.046c04");

        Assert.Equal("192.168.1.5", host);
    }

    [Fact]
    public void SelectCameraHost_ReturnsNullForAmbiguousList()
    {
        const string json = """
            {
              "sources": [
                {"url":"xiaomi://u:de@192.168.1.2?did=111&model=other"},
                {"url":"xiaomi://u:de@192.168.1.5?did=222&model=other2"}
              ]
            }
            """;

        Assert.Null(XiaomiCameraConfigParser.SelectCameraHost(json, "1152076530", "c200"));
    }
}
