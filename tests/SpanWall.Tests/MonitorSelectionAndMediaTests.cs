using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using SpanWall.Services;
using Xunit;

namespace SpanWall.Tests;

public sealed class MonitorSelectionAndMediaTests
{
    [Fact]
    public void BuildPerMonitorSelection_TargetingSecondMonitor_PreservesFirst()
    {
        var current = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg" };
        var fallbacks = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\c.jpg" };

        List<string> next = MonitorSelectionHelper.BuildPerMonitorSelection(
            current,
            @"C:\Walls\c.jpg",
            targetMonitorIndex: 1,
            monitorCount: 2,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\a.jpg", @"C:\Walls\c.jpg" }, next);
    }

    [Fact]
    public void BuildPerMonitorSelection_TargetingFirstMonitor_PreservesSecond()
    {
        var current = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg" };
        var fallbacks = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\c.jpg" };

        List<string> next = MonitorSelectionHelper.BuildPerMonitorSelection(
            current,
            @"C:\Walls\c.jpg",
            targetMonitorIndex: 0,
            monitorCount: 2,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\c.jpg", @"C:\Walls\b.jpg" }, next);
    }

    [Fact]
    public void BuildPerMonitorSelection_ThreeMonitors_AndAllowDuplicateWhenChosen()
    {
        var current = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\c.jpg" };
        var fallbacks = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\c.jpg", @"C:\Walls\d.jpg" };

        List<string> thirdUpdated = MonitorSelectionHelper.BuildPerMonitorSelection(
            current,
            @"C:\Walls\d.jpg",
            targetMonitorIndex: 2,
            monitorCount: 3,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\d.jpg" }, thirdUpdated);

        List<string> sameOnFirstTwo = MonitorSelectionHelper.BuildPerMonitorSelection(
            new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg" },
            @"C:\Walls\a.jpg",
            targetMonitorIndex: 1,
            monitorCount: 2,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\a.jpg", @"C:\Walls\a.jpg" }, sameOnFirstTwo);
    }

    [Fact]
    public void BuildPerMonitorSelection_PopulatesMissingSlotsFromFallbacks()
    {
        var current = new[] { @"C:\Walls\a.jpg" };
        var fallbacks = new[] { @"C:\Walls\a.jpg", @"C:\Walls\b.jpg", @"C:\Walls\c.jpg" };

        List<string> next = MonitorSelectionHelper.BuildPerMonitorSelection(
            current,
            @"C:\Walls\c.jpg",
            targetMonitorIndex: 1,
            monitorCount: 2,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\a.jpg", @"C:\Walls\c.jpg" }, next);

        List<string> fromEmpty = MonitorSelectionHelper.BuildPerMonitorSelection(
            Array.Empty<string>(),
            @"C:\Walls\c.jpg",
            targetMonitorIndex: 1,
            monitorCount: 2,
            fallbacks,
            _ => true);

        Assert.Equal(new[] { @"C:\Walls\a.jpg", @"C:\Walls\c.jpg" }, fromEmpty);
    }

    [Fact]
    public void SwapMonitors_AndFormatActiveMonitorBadge_WorkAccurately()
    {
        List<string> swapped = MonitorSelectionHelper.SwapMonitors(new[] { "m1.jpg", "m2.jpg" }, 2);
        Assert.Equal(new[] { "m2.jpg", "m1.jpg" }, swapped);

        Assert.Equal("DISPLAY 1", MonitorSelectionHelper.FormatActiveMonitorBadge("m1.jpg", new[] { "m1.jpg", "m2.jpg" }, 2, true));
        Assert.Equal("DISPLAY 2", MonitorSelectionHelper.FormatActiveMonitorBadge("m2.jpg", new[] { "m1.jpg", "m2.jpg" }, 2, true));
        Assert.Equal("DISPLAY 1 & 2", MonitorSelectionHelper.FormatActiveMonitorBadge("m1.jpg", new[] { "m1.jpg", "m1.jpg" }, 2, true));
        Assert.Equal(string.Empty, MonitorSelectionHelper.FormatActiveMonitorBadge("other.jpg", new[] { "m1.jpg", "m2.jpg" }, 2, true));
        Assert.Equal("ACTIVE", MonitorSelectionHelper.FormatActiveMonitorBadge("span.jpg", new[] { "span.jpg" }, 2, false));
    }

    [Fact]
    public async Task LocalMediaServer_ServesFullPartialHeadAndErrors()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"spanwall_media_{Guid.NewGuid():N}.mp4");
        byte[] payload = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        await File.WriteAllBytesAsync(tempFile, payload);

        try
        {
            using var server = new LocalMediaServer();
            string url = server.RegisterFile(tempFile);
            using var client = new HttpClient();

            using HttpResponseMessage fullResp = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
            Assert.Contains("bytes", fullResp.Headers.AcceptRanges);
            Assert.Equal("video/mp4", fullResp.Content.Headers.ContentType?.MediaType);
            byte[] fullBytes = await fullResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(payload, fullBytes);

            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, url);
            rangeReq.Headers.Range = new RangeHeaderValue(0, 9);
            using HttpResponseMessage partialResp = await client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, partialResp.StatusCode);
            Assert.Equal(new ContentRangeHeaderValue(0, 9, payload.Length), partialResp.Content.Headers.ContentRange);
            byte[] partialBytes = await partialResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(payload[..10], partialBytes);

            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using HttpResponseMessage headResp = await client.SendAsync(headReq);
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(payload.Length, headResp.Content.Headers.ContentLength);
            Assert.Empty(await headResp.Content.ReadAsByteArrayAsync());

            using var badRangeReq = new HttpRequestMessage(HttpMethod.Get, url);
            badRangeReq.Headers.Range = new RangeHeaderValue(9999, 10050);
            using HttpResponseMessage badRangeResp = await client.SendAsync(badRangeReq);
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeResp.StatusCode);

            using HttpResponseMessage notFoundResp = await client.GetAsync($"http://127.0.0.1:{server.Port}/media/nonexistent");
            Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }

    [Fact]
    public void ThumbnailService_CleansUpOrphanTmpFiles_AndExtractsVideoFrameWithoutDeadlock()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spanwall_thumbs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string orphanTmp = Path.Combine(tempDir, "abc123.jpg.tmp.jpg");
            File.WriteAllBytes(orphanTmp, new byte[] { 1, 2, 3 });

            var service = new ThumbnailService(tempDir);
            Assert.False(File.Exists(orphanTmp));

            string tempVideo = Path.Combine(tempDir, "sample.mp4");
            if (TryCreateSyntheticMp4WithFfmpeg(tempVideo))
            {
                DateTime utc = File.GetLastWriteTimeUtc(tempVideo);
                string framePath = service.GetOrCreateVideoFramePath(tempVideo, utc);

                Assert.True(File.Exists(framePath));
                byte[] jpeg = File.ReadAllBytes(framePath);
                Assert.True(jpeg.Length > 500, "Expected extracted JPEG frame from synthetic video");
                Assert.Equal(0xFF, jpeg[0]);
                Assert.Equal(0xD8, jpeg[1]);
                Assert.Empty(Directory.EnumerateFiles(tempDir, "*.tmp.jpg"));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static bool TryCreateSyntheticMp4WithFfmpeg(string outputMp4)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-nostdin -loglevel error -y -f lavfi -i color=c=gold:s=320x180:d=1 -c:v libx264 -pix_fmt yuv420p \"{outputMp4}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using Process? proc = Process.Start(psi);
            if (proc is null) return false;
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0 && File.Exists(outputMp4);
        }
        catch
        {
            return false;
        }
    }
}
