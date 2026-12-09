using System.Text.Json;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record AttachmentInput(string FileName, string Data, string? ContentType = null);

internal static partial class AttachmentData {
    internal const long DefaultMaxBytes = 10 * 1024 * 1024;
    internal const int MaxFiles = 10;

    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase) {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".bmp"] = "image/bmp", [".webp"] = "image/webp", [".svg"] = "image/svg+xml", [".pdf"] = "application/pdf",
        [".txt"] = "text/plain", [".log"] = "text/plain", [".csv"] = "text/csv", [".json"] = "application/json",
        [".xml"] = "application/xml", [".html"] = "text/html", [".htm"] = "text/html", [".md"] = "text/markdown",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".zip"] = "application/zip", [".eml"] = "message/rfc822", [".msg"] = "application/vnd.ms-outlook"
    };

    [GeneratedRegex(@"^data:(?<type>[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+)?(?<params>(;[^;,]*)*?);base64,(?<data>.*)$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex DataUriPattern();

    [GeneratedRegex(@"^[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MediaTypePattern();

    internal static string MediaType(string fileName) =>
        MediaTypes.GetValueOrDefault(Path.GetExtension(fileName), "application/octet-stream");

    /// <summary>
    /// The file as a data URI. HaloPSA silently drops plain base64 in <c>attachments</c> (and fails on it in
    /// <c>POST /Attachment</c>), so plain base64 is always wrapped.
    /// </summary>
    internal static AttachmentUpload ToUpload(AttachmentInput input, long maxBytes, int? ticketId = null, bool? showForUsers = null) {
        ArgumentNullException.ThrowIfNull(input);
        var fileName = SafeFileName(input.FileName);
        var text = input.Data?.Trim() ?? "";
        if (text.Length == 0) {
            throw new ToolInputException($"{fileName} has no data");
        }

        string? uriType = null;
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) {
            var match = DataUriPattern().Match(text);
            if (!match.Success) {
                throw new ToolInputException($"{fileName}: a data URI must look like data:<type>;base64,<data>");
            }
            uriType = match.Groups["type"].Success && match.Groups["type"].Length > 0 ? match.Groups["type"].Value : null;
            text = match.Groups["data"].Value;
        }

        var bytes = Decode(fileName, text);
        if (bytes.LongLength > maxBytes) {
            throw new ToolInputException($"{fileName} is {bytes.LongLength} bytes; the limit is {maxBytes}");
        }
        var type = input.ContentType?.Trim() is { Length: > 0 } given
            ? MediaTypePattern().IsMatch(given) ? given : throw new ToolInputException($"{fileName}: content_type '{given}' isn't a media type such as image/png")
            : uriType ?? MediaType(fileName);
        return new AttachmentUpload(fileName, $"data:{type};base64,{Convert.ToBase64String(bytes)}", ticketId, showForUsers);
    }

    internal static IReadOnlyList<AttachmentInput> ParseList(JsonElement? attachments) {
        if (attachments is not { } list || list.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) {
            return [];
        }
        if (list.ValueKind == JsonValueKind.String) {
            var text = list.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(text)) {
                return [];
            }
            try {
                return ParseList(JsonElement.Parse(text));
            } catch (JsonException) {
                throw new ToolInputException("attachments must be a JSON array of {filename, data} objects");
            }
        }
        if (list.ValueKind != JsonValueKind.Array) {
            throw new ToolInputException("attachments must be a JSON array of {filename, data} objects");
        }
        var items = list.EnumerateArray().Select(item =>
            item.ValueKind == JsonValueKind.Object
            && HaloPsaJson.String(item, "filename") is { } name
            && HaloPsaJson.String(item, "data") is { } data
                ? new AttachmentInput(name, data, HaloPsaJson.String(item, "content_type"))
                : throw new ToolInputException("each attachment needs filename and data (base64 or a data URI)")).ToList();
        return items.Count <= MaxFiles ? items : throw new ToolInputException($"at most {MaxFiles} attachments per call");
    }

    private static byte[] Decode(string fileName, string base64) {
        var compact = new string([.. base64.Where(c => !char.IsWhiteSpace(c))]);
        var buffer = new byte[compact.Length * 3 / 4 + 3];
        return Convert.TryFromBase64String(compact, buffer, out var written)
            ? buffer[..written]
            : throw new ToolInputException($"{fileName}: data must be base64 or a data URI (data:<type>;base64,<data>)");
    }

    private static string SafeFileName(string? name) {
        var trimmed = Path.GetFileName((name ?? "").Replace('\\', '/').Trim());
        return trimmed.Length is > 0 and <= 255 && !trimmed.Any(char.IsControl)
            ? trimmed
            : throw new ToolInputException("each attachment needs a file name of up to 255 characters");
    }
}
