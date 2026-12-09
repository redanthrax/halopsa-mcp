using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int MaxInlineTextChars = 100_000;

    private static readonly string[] AttachmentFields = [
        "id", "filename", "desc", "filesize", "datecreated", "ticket_id", "action_id", "showforusers", "isimage", "type", "content_type"
    ];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List a ticket's attachments: id, file name (desc holds the original name), size, date and whether the end user can see it. " +
                 "Rows HaloPSA returns for other tickets are dropped.")]
    public static Task<string> HalopsaListAttachments(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Ticket ID")] int ticket_id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Attachment",
                new Dictionary<string, string> { ["ticket_id"] = ticket_id.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                [HaloPsaCacheTags.Ticket(ticket_id)], cancellationToken).ConfigureAwait(false);
            var page = new PagedRows(HaloPsaJson.Rows(data), false, null, 1)
                .Recheck(row => (HaloPsaJson.Int(row, "ticket_id") ?? HaloPsaJson.Int(row, "faultid")) == ticket_id);
            return RenderRows("attachments", new HaloPsa.Queries.PagedListResult(page.Rows, false, page.DroppedByRecheck), AttachmentFields);
        }, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Attach a file to a ticket. data is base64 or a data URI; plain base64 is converted, because HaloPSA silently drops it. " +
                 "Hidden from the end user unless visible_to_user=true. Sends no email.")]
    public static Task<string> HalopsaUploadAttachment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        AttachmentOptions attachmentOptions,
        [Description("Ticket ID")] int ticket_id,
        [Description("File name, e.g. screenshot.png")] string filename,
        [Description("File content: base64, or a data URI (data:<type>;base64,...)")] string data,
        [Description("Media type, e.g. image/png; by default taken from the data URI or the file name")] string? content_type = null,
        [Description("Let the end user see the file")] bool visible_to_user = false,
        CancellationToken cancellationToken = default) {
        var upload = AttachmentData.ToUpload(new AttachmentInput(filename, data, content_type), attachmentOptions.MaxBytes, ticket_id, visible_to_user);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            JsonElement result;
            try {
                result = await client.PostAsync<JsonElement>("/api/Attachment", new[] { upload }, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            } finally {
                await client.InvalidateCacheAsync(
                    [HaloPsaCacheTags.Attachments, HaloPsaCacheTags.Ticket(ticket_id), HaloPsaCacheTags.Tickets], cancellationToken)
                    .ConfigureAwait(false);
            }
            var id = HaloPsaJson.First(result) is { } saved ? HaloPsaJson.Int(saved, "id") : null;
            return ToJson(new {
                success = id is > 0,
                ticket_id,
                attachment_id = id,
                filename = upload.FileName,
                visible_to_user,
                message = id is > 0
                    ? $"{upload.FileName} attached to ticket #{ticket_id}."
                    : "HaloPSA didn't confirm the upload. Check with halopsa_list_attachments before trying again."
            });
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Download an attachment's content. HaloPSA hands out a short-lived link, fetched without credentials over HTTPS " +
                 "from the HaloPSA host or an allowed storage host, with no redirects and a size limit. Images come back as images, " +
                 "text as text and other files as an embedded resource. Images and other files over the server's inline limits " +
                 "return only their name, type and size.")]
    public static async Task<CallToolResult> HalopsaDownloadAttachment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        AttachmentDownloader downloader,
        [Description("Attachment ID (halopsa_list_attachments)")] int attachment_id,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client is null) {
            return new CallToolResult { Content = [new TextContentBlock { Text = HaloPsaMcpConstants.AuthRequiredMessage(appConfig) }] };
        }
        var meta = await client.GetAsync<JsonElement>($"/api/Attachment/{attachment_id}", cancellationToken: cancellationToken).ConfigureAwait(false);
        var link = HaloPsaJson.String(meta, "link");
        var file = await downloader.DownloadAsync(link, appConfig.HaloPsa.Url, cancellationToken).ConfigureAwait(false);
        var name = AttachmentName(meta)
            ?? AttachmentName(await AttachmentRowAsync(client, attachment_id, cancellationToken).ConfigureAwait(false))
            ?? (file.FileName is { Length: > 0 } served ? Path.GetFileName(served) : null)
            ?? $"attachment-{attachment_id}";
        var type = file.ContentType is { Length: > 0 } t && t != "application/octet-stream" ? t : AttachmentData.MediaType(name);

        var info = new JsonObject {
            ["attachment_id"] = attachment_id,
            ["filename"] = name,
            ["content_type"] = type,
            ["size"] = file.Content.Length
        };
        var result = new CallToolResult { Content = [] };
        var image = type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && type != "image/svg+xml";
        var text = !image && IsText(type) ? TryUtf8(file.Content) : null;
        var (inlineLimit, limitEnv) = image
            ? (downloader.Options.InlineImageBytes, AttachmentOptions.InlineImageBytesEnv)
            : (downloader.Options.InlineBytes, AttachmentOptions.InlineBytesEnv);
        if (text is null && file.Content.Length > inlineLimit) {
            info["inline"] = false;
            info["message"] = string.Create(CultureInfo.InvariantCulture,
                $"The file is {file.Content.Length} bytes, too large to return inline (this server returns {(image ? "images" : "files")} up to {inlineLimit} bytes, {limitEnv}). Open it in HaloPSA instead.");
            result.Content.Add(new TextContentBlock { Text = info.ToJsonString(IndentedJsonOptions) });
        } else if (image) {
            result.Content.Add(new TextContentBlock { Text = info.ToJsonString(IndentedJsonOptions) });
            result.Content.Add(ImageContentBlock.FromBytes(file.Content, type));
        } else if (text is not null) {
            info["truncated"] = text.Length > MaxInlineTextChars;
            info["text"] = text.Length > MaxInlineTextChars ? text[..MaxInlineTextChars] : text;
            result.Content.Add(new TextContentBlock { Text = info.ToJsonString(IndentedJsonOptions) });
        } else {
            result.Content.Add(new TextContentBlock { Text = info.ToJsonString(IndentedJsonOptions) });
            result.Content.Add(new EmbeddedResourceBlock {
                Resource = BlobResourceContents.FromBytes(file.Content, $"halopsa://attachment/{attachment_id}/{Uri.EscapeDataString(name)}", type)
            });
        }
        return result;
    }

    private static string? AttachmentName(JsonElement row) =>
        HaloPsaJson.String(row, "desc") is { Length: > 0 } original ? original
        : HaloPsaJson.String(row, "filename") is { Length: > 0 } stored ? stored
        : null;

    private static async Task<JsonElement> AttachmentRowAsync(HaloPsaClient client, int attachmentId, CancellationToken cancellationToken) {
        try {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Attachment",
                new Dictionary<string, string> { ["one_attachment_id"] = attachmentId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                [HaloPsaCacheTags.Entity(HaloPsaCacheTags.AttachmentArea, attachmentId)], cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.Rows(data).FirstOrDefault(r => HaloPsaJson.Int(r, "id") == attachmentId);
        } catch (HaloPsaApiException) {
            return default;
        }
    }

    private static bool IsText(string type) =>
        type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || type is "application/json" or "application/xml" or "application/csv" or "image/svg+xml";

    private static string? TryUtf8(byte[] content) {
        try {
            return new UTF8Encoding(false, true).GetString(content);
        } catch (DecoderFallbackException) {
            return null;
        }
    }
}
