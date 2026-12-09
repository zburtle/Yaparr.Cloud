using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Yaparr.Cloud;

/// <summary>
/// <c>POST /v1/logs</c>: a Yaparr app whose owner turned on "Send logs to the developer" posts a report here, compressed. No account and no token (most
/// people have neither), so what protects it is its limits: a small body, a smallish one unpacked, so many an hour from one address, and a limit on how much is
/// held (<see cref="LogReportStore"/>). Off unless <see cref="ServiceOptions.LogReports"/> is set. Whoever runs the service reads the reports in the admin
/// portal (<see cref="LogReportPages"/>). The sender's address is used for the limit and not kept.
/// </summary>
public static class LogReportApi
{
    public static void MapLogReports(this WebApplication app, ServiceOptions options)
    {
        if (!options.LogReports) return;
        var limiter = new WriteLimiter();

        app.MapPost("/v1/logs", async (HttpContext http, LogReportStore store, CancellationToken cancel) =>
        {
            var max = options.LogReportMaxBytes;
            if (http.Request.ContentLength > max) return Problem(StatusCodes.Status413PayloadTooLarge, "This report is too big.");
            if (!string.Equals(http.Request.Headers.ContentEncoding.ToString(), "gzip", StringComparison.OrdinalIgnoreCase))
                return Problem(StatusCodes.Status400BadRequest, "A report is sent compressed (Content-Encoding: gzip).");
            if (!limiter.TryTake(http.Connection.RemoteIpAddress?.ToString() ?? "unknown", options.LogReportsPerHour))
                return Problem(StatusCodes.Status429TooManyRequests, "Too many reports in the last hour. Try again later.");
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = max + 1;

            byte[]? compressed;
            try { compressed = await ReadAtMostAsync(http.Request.Body, max, cancel); }
            catch (BadHttpRequestException) { compressed = null; }
            if (compressed == null) return Problem(StatusCodes.Status413PayloadTooLarge, "This report is too big.");

            LogReport? report;
            try
            {
                await using var zip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
                // Unpacked only as far as the limit: a few bytes can unpack to gigabytes.
                if (await ReadAtMostAsync(zip, options.LogReportMaxUnpackedBytes, cancel) is not { } unpacked)
                    return Problem(StatusCodes.Status413PayloadTooLarge, "This report is too big.");
                report = JsonSerializer.Deserialize<LogReport>(unpacked, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { report = null; }
            if (report is not { Format: 1 } || !LogReportStore.IsId(report.Id)) return Problem(StatusCodes.Status400BadRequest, "That is not a log report.");

            store.Save(report, compressed);
            return Results.NoContent();
        });
    }

    /// <summary>Everything in the stream, or null if there is more than <paramref name="max"/> bytes of it.</summary>
    private static async Task<byte[]?> ReadAtMostAsync(Stream from, int max, CancellationToken cancel)
    {
        var read = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await from.ReadAsync(buffer, cancel)) > 0)
        {
            if (read.Length + n > max) return null;
            read.Write(buffer, 0, n);
        }
        return read.ToArray();
    }

    private static IResult Problem(int status, string message) => Results.Json(new { error = message }, statusCode: status);
}
