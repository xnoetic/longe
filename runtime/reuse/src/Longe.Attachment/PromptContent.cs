using Longe.Core;
using Longe.Storage.Gc;

namespace Longe.Attachment;

/// <summary>
/// upload-shaped prompt 内容段：一段文本、一张 base64 编码图片，或一个文件上传
/// 回执（wire 上的 <c>{type:'file',receiptId}</c>）。这是进入 Host admission 的
/// 唯一 wire 形态——调用方给出的 attachment 引用不被接受，Client 无法伪造它从未
/// 上传的 attachmentId；引用只能由 Host 在 admission 落盘后产生，文件侧也只能
/// 由 Host 把 receiptId 解析成 <see cref="FileAttachmentRef"/>。
/// </summary>
public sealed record PromptContentPart
{
    /// <summary>文本段内容；图片/文件段为 null。</summary>
    public string? Text { get; init; }

    /// <summary>图片段 envelope；文本/文件段为 null。</summary>
    public EncodedImageAttachment? Image { get; init; }

    /// <summary>文件段的上传回执 id；文本/图片段为 null。</summary>
    public string? FileReceiptId { get; init; }

    /// <summary>创建文本段。</summary>
    public static PromptContentPart FromText(string text) => new() { Text = text };

    /// <summary>创建图片段。</summary>
    public static PromptContentPart FromImage(EncodedImageAttachment image) => new() { Image = image };

    /// <summary>创建文件段（携带 <c>fileUploads/upload</c> 或二进制端点发的回执 id）。</summary>
    public static PromptContentPart FromFileReceipt(string receiptId) => new() { FileReceiptId = receiptId };
}

/// <summary>
/// Host-internal prompt 内容段（上游 <c>AttachmentAdmissionPart</c>）：文件回执
/// 已由 file-uploads 解析成 durable 引用，图片仍是待准入的编码。admission 只接受
/// 这一形态——receiptId 永远不会穿过 admission 边界。
/// </summary>
public sealed record AttachmentAdmissionPart
{
    /// <summary>文本段内容；图片/文件段为 null。</summary>
    public string? Text { get; init; }

    /// <summary>图片段 envelope；文本/文件段为 null。</summary>
    public EncodedImageAttachment? Image { get; init; }

    /// <summary>文件段的 durable 引用；文本/图片段为 null。</summary>
    public FileAttachmentRef? File { get; init; }

    /// <summary>创建文本段。</summary>
    public static AttachmentAdmissionPart FromText(string text) => new() { Text = text };

    /// <summary>创建图片段。</summary>
    public static AttachmentAdmissionPart FromImage(EncodedImageAttachment image) => new() { Image = image };

    /// <summary>创建文件段。</summary>
    public static AttachmentAdmissionPart FromFile(FileAttachmentRef file) => new() { File = file };
}

/// <summary>admission 后的 prompt 内容段：文本保持原位，图片/文件替换为 refs-only 消息块。</summary>
/// <param name="Text">文本段内容；图片/文件段为 null。</param>
/// <param name="Attachment">图片段的引用块；其他段为 null。</param>
/// <param name="File">文件段的引用块；其他段为 null。</param>
public sealed record AdmittedPromptContentPart(
    string? Text,
    MessageAttachment? Attachment,
    MessageFileAttachment? File);

/// <summary>
/// 把一批 upload-shaped prompt 内容经 <c>IAttachmentStore</c> 原子转换为
/// refs-only 消息块。无图片的批次零 attachment I/O（文本与已 durable 的文件引用
/// 原样穿过）；图片批次在批前完成计数/字节校验、逐图规范化后按原顺序换成引用，
/// text 与 file 部分位置不变。
/// </summary>
public static class PromptContentAdmission
{
    /// <summary>
    /// admission 一批 prompt 内容。失败（非法 base64、批次超限、解码失败）在任何
    /// 引用产生前以 <see cref="AttachmentException"/> 拒绝，不会留下部分结果。
    /// </summary>
    /// <param name="store">组合中的附件存储。</param>
    /// <param name="parts">文件回执已解析的内容段批次。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>与输入同序的内容段；图片段已替换为 content-addressed 引用块。</returns>
    public static ValueTask<IReadOnlyList<AdmittedPromptContentPart>> AdmitPromptContentAsync(
        IAttachmentStore store,
        IReadOnlyList<AttachmentAdmissionPart> parts,
        CancellationToken cancellation = default)
        => AdmitPromptContentAsync(store, parts, publications: null, StorageGcDefaults.SendLeaseLifetime, cancellation);

    /// <summary>
    /// admission 一批 prompt 内容，并在 <paramref name="publications"/> 存在时为本次
    /// 发送的图片/文件引用创建短发布租约（覆盖 admission → durable append 的窗口）。
    /// </summary>
    public static async ValueTask<IReadOnlyList<AdmittedPromptContentPart>> AdmitPromptContentAsync(
        IAttachmentStore store,
        IReadOnlyList<AttachmentAdmissionPart> parts,
        IStorageGcPublications? publications,
        TimeSpan leaseLifetime,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(parts);

        EncodedImageAttachment[] images;
        var imageOrdinals = new int[parts.Count];
        var count = 0;
        for (var index = 0; index < parts.Count; index++)
        {
            if (parts[index].Image is { } image)
            {
                imageOrdinals[count] = index;
                count++;
            }
        }

        images = new EncodedImageAttachment[count];
        for (var index = 0; index < count; index++)
        {
            images[index] = parts[imageOrdinals[index]].Image!;
        }

        // 旧对象去重不会刷新 mtime，所以必须先取得租约、由 store 在对象可见之前登记
        // 真实落盘 id（归一化后的 AttachmentId，而不是原始上传字节的摘要）；租约失败
        // 一律 fail closed。纯文本批次没有任何受保护对象，不建租约。
        var needsProtection = count > 0 || parts.Any(part => part.File is not null);
        var lease = needsProtection
            ? await AcquireAndProtectAsync(
                store, parts, publications, leaseLifetime, cancellation).ConfigureAwait(false)
            : null;
        try
        {
            if (count == 0)
            {
                // 无图片投递零 attachment I/O：不触碰 store，文本与文件引用原样穿过。
                var passthrough = parts.Select((part, index) => new AdmittedPromptContentPart(
                    part.File is null ? part.Text : null,
                    null,
                    part.File is { } file
                        ? new MessageFileAttachment(file.AttachmentId, file.Name, file.Bytes, index)
                        : null)).ToArray();
                if (lease is not null)
                {
                    await lease.DetachAsync(cancellation).ConfigureAwait(false);
                    lease = null;
                }
                return passthrough;
            }

            // 上游 admitPromptContent 把图片批交给 attachments.admitEncodedImages：
            // canonical base64 与空载荷判定在 store 边界统一完成（共享入口语义）。
            var admitted = await store.AdmitEncodedImagesAsync(images, lease, cancellation).ConfigureAwait(false);
            var attachments = new MessageAttachment?[parts.Count];
            for (var index = 0; index < admitted.Length; index++)
            {
                // Order 是「消息 text/image/file 交错序列中的位置（0 起）」：取图片段在
                // 整批 parts 中的真实下标（imageOrdinals[index]），不是图片子批内序号——
                // 下游按 Order 落位（Agent 的 contents[block.Order]、SessionWire 的
                // Insert(image.Order, …)），交错保序由此成立。文件段同规则。
                attachments[imageOrdinals[index]] = admitted[index].ToMessageAttachment(imageOrdinals[index]);
            }

            var result = new List<AdmittedPromptContentPart>(parts.Count);
            for (var index = 0; index < parts.Count; index++)
            {
                if (attachments[index] is { } attachment)
                {
                    result.Add(new AdmittedPromptContentPart(null, attachment, null));
                }
                else if (parts[index].File is { } file)
                {
                    result.Add(new AdmittedPromptContentPart(
                        null, null, new MessageFileAttachment(file.AttachmentId, file.Name, file.Bytes, index)));
                }
                else
                {
                    result.Add(new AdmittedPromptContentPart(parts[index].Text, null, null));
                }
            }

            if (lease is not null)
            {
                await lease.DetachAsync(cancellation).ConfigureAwait(false);
                lease = null;
            }
            return result;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 取得本次发送的发布租约，并在准入之前登记已经是 durable 的文件引用。
    /// </summary>
    /// <remarks>
    /// 图片的受保护 id 由 store 在对象可见之前登记（<see cref="IAttachmentStore"/>
    /// 的带保护准入重载）：图片经 <c>ImageAdmission.NormalizeAsync</c> 重编码后以
    /// 归一化字节摘要作为 AttachmentId，原始上传字节的摘要与它对不上，提前登记
    /// 原始摘要会在去重命中旧对象时漏保。文件引用的 id 在准入前已知，因此先登记。
    /// </remarks>
    private static async ValueTask<IReferencePublicationLease?> AcquireAndProtectAsync(
        IAttachmentStore store,
        IReadOnlyList<AttachmentAdmissionPart> parts,
        IStorageGcPublications? publications,
        TimeSpan leaseLifetime,
        CancellationToken cancellation)
    {
        if (publications is null || store.StorageRoot is not { } root)
        {
            // provider 不参与引用回收，或宿主没有装载引用感知 GC（没有删除路径）。
            return null;
        }

        var lease = await publications.AcquireAsync(
            StorageGcRootKind.Attachments,
            root,
            leaseLifetime,
            cancellation).ConfigureAwait(false);
        try
        {
            foreach (var part in parts)
            {
                if (part.File is { } file)
                {
                    await lease.ProtectAsync(file.AttachmentId, cancellation).ConfigureAwait(false);
                }
            }

            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
