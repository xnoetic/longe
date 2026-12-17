using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Longe.Attachment;

/// <summary>已由平台 consumer 核准配对主人后取得的瞬时字节；不能序列化到 Session。</summary>
/// <param name="Bytes">有界平台资源内容。</param>
/// <param name="Name">仅用于显示的名称，由 store 清理为叶名。</param>
/// <param name="RequireImage">图片消息为 true，错误图片不能伪装成普通文件。</param>
public sealed record ReceivedMedia(byte[] Bytes, string? Name, bool RequireImage);

/// <summary>复用既有 PromptContentAdmission，把合法媒体转换成 refs-only 输入；无 URL/path 入口。</summary>
public static class ReceivedMediaAdmission
{
    /// <summary>按文本/媒体顺序准入，最多八个资源、单个 20 MiB、总共 40 MiB；取消覆盖 store 操作。</summary>
    public static async ValueTask<IReadOnlyList<AdmittedPromptContentPart>> AdmitAsync(
        IAttachmentStore store, string text, IReadOnlyList<ReceivedMedia> media, CancellationToken cancellation = default)
    {
        if (media.Count > 8 || media.Sum(item => (long)item.Bytes.Length) > 40 * 1024 * 1024)
            throw new AttachmentException(AttachmentErrorCodes.TooLarge, "channel media batch exceeds byte/count limit");
        List<AttachmentAdmissionPart> parts = [AttachmentAdmissionPart.FromText(string.IsNullOrEmpty(text) ? "附件" : text)];
        foreach (var item in media)
        {
            cancellation.ThrowIfCancellationRequested();
            if (item.Bytes.Length > 20 * 1024 * 1024)
                throw new AttachmentException(AttachmentErrorCodes.TooLarge, "channel media exceeds byte limit");
            var type = AttachmentMedia.Sniff(item.Bytes);
            if (type is not null)
                parts.Add(AttachmentAdmissionPart.FromImage(new EncodedImageAttachment(type, Convert.ToBase64String(item.Bytes), item.Name)));
            else
            {
                if (item.RequireImage) throw new AttachmentException(AttachmentErrorCodes.InvalidImage, "platform image is not a valid image");
                var file = await store.SaveFileStreamAsync(new SaveFileStreamAttachment(Chunks(item.Bytes, cancellation), item.Name, cancellation)).ConfigureAwait(false);
                parts.Add(AttachmentAdmissionPart.FromFile(file));
            }
        }
        return await PromptContentAdmission.AdmitPromptContentAsync(store, parts, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// 判定一次媒体准入失败是否为**确定性拒绝**：同一份输入重试永远不会成功，渠道因此应当结算并推进
    /// 游标（而不是把整轮轮询卡在一条毒消息上）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 采用**白名单**：只有「输入本身被拒」的稳定码算确定性拒绝——超限、格式不受支持、图片准入各码、
    /// base64/引用形态非法。存储状态问题（<see cref="AttachmentErrorCodes.Io"/>、
    /// <see cref="AttachmentErrorCodes.ReadFailed"/>、<see cref="AttachmentErrorCodes.Corrupt"/>、
    /// <see cref="AttachmentErrorCodes.NotFound"/>、<see cref="AttachmentErrorCodes.DigestMismatch"/>、
    /// 磁盘满/权限/fence 导致的落盘失败）重试仍可能成功，结算就等于永久丢掉这条消息；未登记的码
    /// （含将来新增的码）一律不结算。
    /// </para>
    /// <para>
    /// <see cref="AttachmentErrorCodes.WriteFailed"/> 与 <see cref="AttachmentErrorCodes.NormalizationFailed"/>
    /// 刻意共用同一个码值：只有不带存储失败 inner 的那一支（规范化失败，inner 为 null 或非存储异常）
    /// 才算输入拒绝；<c>LocalAttachmentStore</c> 的落盘失败总是把原始存储异常包成 inner。
    /// </para>
    /// <para>
    /// <see cref="InvalidDataException"/> 与 <see cref="FormatException"/> 来自渠道 transport 自身的载荷/
    /// 密钥解析，<see cref="CryptographicException"/> 来自渠道 CDN 密文解密失败，两者与输入同源。
    /// </para>
    /// </remarks>
    /// <param name="error">媒体准入路径抛出的异常。</param>
    /// <returns>确定性拒绝返回 <see langword="true"/>。</returns>
    public static bool IsDeterministicRejection(Exception error)
        => error switch
        {
            // 输入本身被拒：同一份字节/引用重试永远不会成功。
            AttachmentException
            {
                Code: AttachmentErrorCodes.TooLarge or AttachmentErrorCodes.UnsupportedMedia
                    or AttachmentErrorCodes.TooManyImages or AttachmentErrorCodes.TooManyImageBytes
                    or AttachmentErrorCodes.ImageTooLarge or AttachmentErrorCodes.ImageTooManyPixels
                    or AttachmentErrorCodes.ImageDimensionTooLarge or AttachmentErrorCodes.InvalidImage
                    or AttachmentErrorCodes.ImageTypeMismatch or AttachmentErrorCodes.UnsupportedImageType
                    or AttachmentErrorCodes.InvalidImageBase64 or AttachmentErrorCodes.InvalidFileBase64
                    or AttachmentErrorCodes.InvalidAttachmentRef,
            } => true,
            // ATTACHMENT_WRITE_FAILED：规范化失败（无存储 inner）是输入拒绝，落盘失败不是。
            AttachmentException { Code: AttachmentErrorCodes.WriteFailed } failure
                => !IsStorageFailure(failure.InnerException),
            // 渠道 transport 自身的载荷/密钥解析与密文解密。
            InvalidDataException or FormatException or CryptographicException => true,
            _ => false,
        };

    /// <summary>判定 inner 是否表示一次存储状态失败（I/O、权限、附件域存储错误）。</summary>
    /// <param name="inner">原始异常，可为 null。</param>
    /// <returns>存储失败返回 <see langword="true"/>。</returns>
    private static bool IsStorageFailure(Exception? inner)
        => inner is IOException or UnauthorizedAccessException or AttachmentException;

    private static async IAsyncEnumerable<byte[]> Chunks(byte[] bytes, [EnumeratorCancellation] CancellationToken token)
    {
        for (var offset = 0; offset < bytes.Length; offset += 64 * 1024)
        {
            token.ThrowIfCancellationRequested();
            yield return bytes.AsSpan(offset, Math.Min(64 * 1024, bytes.Length - offset)).ToArray();
        }
        await Task.CompletedTask;
    }
}
