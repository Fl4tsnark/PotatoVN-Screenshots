using System.Globalization;
using System.Text;
using System.Text.Json;
using PotatoVN.ScreenshotAlbum.Models;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Read-only adapter for PotatoVN-PlaySessions-Plugin's JSONL history and active-session snapshot.
/// Missing or partially-written files are treated as empty and never modified.
/// </summary>
internal sealed class PlaySessionsReader
{
    private const string ActiveSessionsFileName = "active-sessions.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async Task<List<PlaySessionInterval>> ReadAsync(
        AlbumSettings settings,
        CancellationToken ct = default)
    {
        var result = new List<PlaySessionInterval>();
        if (settings is null)
        {
            return result;
        }

        try
        {
            string sessionsPath = ResolveSessionsPath(settings);
            await ReadCompletedSessionsAsync(sessionsPath, result, ct).ConfigureAwait(false);

            string? directory = Path.GetDirectoryName(sessionsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                string activePath = Path.Combine(directory!, ActiveSessionsFileName);
                await ReadActiveSessionsAsync(activePath, result, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Invalid or inaccessible configured path: behave as if no history exists.
        }

        return result
            .OrderBy(static interval => interval.Start)
            .ToList();
    }

    private static string ResolveSessionsPath(AlbumSettings settings)
    {
        string path = string.IsNullOrWhiteSpace(settings.PlaySessionsFilePath)
            ? AlbumSettings.ComputeDefaultPlaySessionsFilePath()
            : settings.PlaySessionsFilePath.Trim();
        return Environment.ExpandEnvironmentVariables(path);
    }

    private static async Task ReadCompletedSessionsAsync(
        string path,
        List<PlaySessionInterval> output,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            await using var stream = OpenSharedReadStream(path, useAsync: true);
            using var reader = new StreamReader(
                stream,
                Utf8NoBom,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: false);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                PlaySessionInterval? interval = ParseCompletedSession(line);
                if (interval is not null)
                {
                    output.Add(interval);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Missing, inaccessible, or transiently locked file: treat it as having no data.
        }
    }

    private static async Task ReadActiveSessionsAsync(
        string path,
        List<PlaySessionInterval> output,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            await using var stream = OpenSharedReadStream(path, useAsync: true);
            using var reader = new StreamReader(
                stream,
                Utf8NoBom,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: false);
            string json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("sessions", out JsonElement sessions) ||
                sessions.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement entry in sessions.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                PlaySessionInterval? interval = ParseActiveSession(entry);
                if (interval is not null)
                {
                    output.Add(interval);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Malformed or transiently unavailable active-session file: ignore it.
        }
    }

    private static PlaySessionInterval? ParseCompletedSession(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryReadGameUuid(root, out Guid gameUuid) ||
                !TryReadTimestamp(root, "start", out DateTimeOffset start) ||
                !TryReadTimestamp(root, "end", out DateTimeOffset end) ||
                end < start)
            {
                return null;
            }

            string? endReason = null;
            if (root.TryGetProperty("endReason", out JsonElement reasonElement) &&
                reasonElement.ValueKind == JsonValueKind.String)
            {
                endReason = reasonElement.GetString();
            }

            return new PlaySessionInterval
            {
                GameUuid = gameUuid,
                Start = start,
                End = end,
                EndReason = endReason
            };
        }
        catch (JsonException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static PlaySessionInterval? ParseActiveSession(JsonElement entry)
    {
        try
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !TryReadGameUuid(entry, out Guid gameUuid) ||
                !TryReadTimestamp(entry, "startedAt", out DateTimeOffset start) ||
                !TryReadTimestamp(entry, "lastSeenAt", out DateTimeOffset end) ||
                end < start)
            {
                return null;
            }

            return new PlaySessionInterval
            {
                GameUuid = gameUuid,
                Start = start,
                End = end,
                EndReason = "active"
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadGameUuid(JsonElement element, out Guid gameUuid)
    {
        gameUuid = Guid.Empty;
        return element.TryGetProperty("gameUuid", out JsonElement uuidElement) &&
               uuidElement.ValueKind == JsonValueKind.String &&
               Guid.TryParse(uuidElement.GetString(), out gameUuid) &&
               gameUuid != Guid.Empty;
    }

    private static bool TryReadTimestamp(
        JsonElement element,
        string propertyName,
        out DateTimeOffset value)
    {
        value = default;
        return element.TryGetProperty(propertyName, out JsonElement timestampElement) &&
               timestampElement.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParse(
                   timestampElement.GetString(),
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.RoundtripKind,
                   out value);
    }

    private static FileStream OpenSharedReadStream(string path, bool useAsync)
    {
        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: useAsync);
    }
}
