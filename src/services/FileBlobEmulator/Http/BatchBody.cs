using System.Globalization;
using System.Text;

namespace FileBlobEmulator.Http;

/// <summary>One request inside a multipart/mixed batch.</summary>
internal sealed record BatchPart(string? ContentId, string Method, string Target, List<KeyValuePair<string, string>> Headers, byte[] Body);

/// <summary>Reads and writes multipart/mixed bodies whose parts are HTTP messages, as used by Blob and Table batches.</summary>
internal static class BatchBody
{
    private const string LineEnd = "\r\n";

    public static string Boundary(string? contentType)
    {
        var value = contentType?.Split(';', StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))?["boundary=".Length..].Trim('"');
        return string.IsNullOrEmpty(value) || !contentType!.StartsWith("multipart/mixed", StringComparison.OrdinalIgnoreCase)
            ? throw StorageException.InvalidHeader("Content-Type", contentType)
            : value;
    }

    /// <summary>Splits a multipart body into the raw text of its parts.</summary>
    public static List<string> Split(string body, string boundary)
    {
        var parts = new List<string>();
        var delimiter = "--" + boundary;
        var position = FindDelimiter(body, delimiter, 0);
        while (position >= 0)
        {
            var start = position + delimiter.Length;
            if (string.CompareOrdinal(body, start, "--", 0, 2) == 0)
                return parts;
            var next = FindDelimiter(body, delimiter, start);
            if (next < 0)
                break;
            // The line break before a delimiter belongs to the delimiter.
            var text = body[start..next];
            text = text.EndsWith(LineEnd, StringComparison.Ordinal) ? text[..^2] : text.TrimEnd('\n');
            parts.Add(text.StartsWith(LineEnd, StringComparison.Ordinal) ? text[2..] : text.TrimStart('\n'));
            position = next;
        }

        throw Invalid("The multipart body has no closing boundary.");
    }

    public static BatchPart ParseRequest(string part)
    {
        var (outer, message) = SplitHead(part);
        if (message is null)
            throw Invalid("A batch part contains no request.");
        var contentId = Headers(outer.Split('\n')).Find(header => header.Key.Equals("Content-ID", StringComparison.OrdinalIgnoreCase)).Value;
        var (head, content) = SplitHead(message.TrimStart('\r', '\n'));
        var lines = head.Split('\n');
        var request = lines[0].Trim().Split(' ');
        if (request.Length != 3)
            throw Invalid($"The request line '{lines[0].Trim()}' of a batch part is not valid.");
        // The .NET SDK leaves out the leading slash when the account is part of the path.
        var target = request[1].StartsWith('/') || request[1].Contains("://", StringComparison.Ordinal) ? request[1] : "/" + request[1];
        return new BatchPart(contentId, request[0], target, Headers(lines.Skip(1)), Encoding.UTF8.GetBytes(content ?? ""));
    }

    /// <summary>The Content-Type of the outer headers of a part, to recognise a nested change set.</summary>
    public static string? ContentType(string part) =>
        Headers(SplitHead(part).Head.Split('\n')).Find(header => header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;

    public static string Content(string part) => SplitHead(part).Body ?? "";

    /// <summary>Appends the response of one part, including its delimiter.</summary>
    public static void AppendResponse(StringBuilder target, string boundary, string? contentId, HttpContext http)
    {
        target.Append("--").Append(boundary).Append(LineEnd)
            .Append("Content-Type: application/http").Append(LineEnd)
            .Append("Content-Transfer-Encoding: binary").Append(LineEnd);
        if (contentId is not null)
            target.Append("Content-ID: ").Append(contentId).Append(LineEnd);
        target.Append(LineEnd).Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {http.Response.StatusCode} {ReasonPhrase(http.Response.StatusCode)}").Append(LineEnd);
        foreach (var (name, value) in http.Response.Headers)
            target.Append(name).Append(": ").Append(value.ToString()).Append(LineEnd);
        target.Append(LineEnd);
        if (http.Response.Body is MemoryStream { Length: > 0 } body)
            target.Append(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
        target.Append(LineEnd);
    }

    public static StorageException Invalid(string message) => new(400, "InvalidInput", message);

    private static string ReasonPhrase(int status) => Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status);

    // A delimiter only counts at the start of a line. The same text may occur inside a body.
    private static int FindDelimiter(string body, string delimiter, int from)
    {
        while (true)
        {
            var index = body.IndexOf(delimiter, from, StringComparison.Ordinal);
            if (index <= 0 || body[index - 1] == '\n')
                return index;
            from = index + 1;
        }
    }

    private static (string Head, string? Body) SplitHead(string text)
    {
        var strict = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (strict >= 0)
            return (text[..strict], text[(strict + 4)..]);
        var loose = text.IndexOf("\n\n", StringComparison.Ordinal);
        return loose >= 0 ? (text[..loose], text[(loose + 2)..]) : (text, null);
    }

    private static List<KeyValuePair<string, string>> Headers(IEnumerable<string> lines) =>
        lines.Select(line => line.Trim()).Where(line => line.Length > 0).Select(line =>
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            return colon > 0
                ? KeyValuePair.Create(line[..colon].Trim(), line[(colon + 1)..].Trim())
                : throw Invalid($"The header line '{line}' of a batch part is not valid.");
        }).ToList();
}
