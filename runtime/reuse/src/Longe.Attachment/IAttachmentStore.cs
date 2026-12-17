using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Longe.Storage.Gc;

namespace Longe.Attachment;

/// <summary>
/// Durable, content-addressed image storage. Committed objects are immutable;
/// reads re-verify the digest so corruption surfaces as
/// <see cref="AttachmentErrorCodes.DigestMismatch"/> instead of bad bytes.
/// </summary>
public interface IAttachmentStore
{
    /// <summary>
    /// Gets the one immutable limits descriptor shared by all image producers.
    /// </summary>
    ImageAttachmentLimits ImageLimits { get; }

    /// <summary>
    /// 可选的本地持久根（供按引用回收的发布租约使用）。不暴露物理布局的 provider
    /// 返回 null；null 时该 provider 的对象不参与引用发布保护。
    /// </summary>
    string? StorageRoot => null;

    /// <summary>通过简短的消费者别名获取同一 descriptor。</summary>
    ImageAttachmentLimits Limits => ImageLimits;

    /// <summary>
    /// Validates an entire ordered image batch before committing any member,
    /// then returns all durable references atomically in input order.
    /// </summary>
    ValueTask<ImmutableArray<AttachmentRef>> AdmitAsync(
        IReadOnlyList<AttachmentInput> inputs,
        CancellationToken cancellation = default);

    /// <summary>
    /// 准入一批图片，并把每个真实落盘对象 id 登记进 <paramref name="protection"/>
    /// （发布租约）。provider 必须在对象可见之前登记：对象一旦可见，GC 就可能把它
    /// 当孤儿删掉；去重命中旧对象时对象早已可见且 mtime 不会刷新，同样必须先登记。
    /// 默认实现只能先准入再登记（provider 的 id 由落盘决定、无法提前给出），本地
    /// provider 覆写为「先登记后发布」。
    /// </summary>
    /// <param name="inputs">同一批待准入图片，顺序即返回顺序。</param>
    /// <param name="protection">发布租约；null 表示本次调用没有引用回收需要保护。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>durable 图片引用，顺序与输入一致。</returns>
    async ValueTask<ImmutableArray<AttachmentRef>> AdmitAsync(
        IReadOnlyList<AttachmentInput> inputs,
        IReferencePublicationLease? protection,
        CancellationToken cancellation = default)
    {
        var admitted = await AdmitAsync(inputs, cancellation).ConfigureAwait(false);
        if (protection is not null)
        {
            foreach (var reference in admitted)
            {
                await protection.ProtectAsync(reference.Id, cancellation).ConfigureAwait(false);
            }
        }

        return admitted;
    }

    /// <summary>验证 canonical 主图并返回宿主只读路径；不支持本地访问时返回 null。</summary>
    ValueTask<string?> ImageHostPathAsync(AttachmentRef reference, CancellationToken cancellation = default)
        => ValueTask.FromResult<string?>(null);

    /// <summary>Reads and digest-verifies the object behind one reference.</summary>
    ValueTask<AttachmentContent> OpenAsync(AttachmentRef reference, CancellationToken cancellation = default);

    /// <summary>验证主图并按本次模型路线的宽高与字节目标生成或复用请求变体；不修改持久引用。</summary>
    ValueTask<RequestImageContent> OpenRequestAsync(AttachmentRef reference, ImageRequestTarget target,
        CancellationToken cancellation = default);

    /// <summary>
    /// Durably commit one file byte-for-byte before its owning session event is
    /// appended. Files carry no admission limits: any byte content and length is
    /// accepted, and the stored object is the exact submitted bytes. Backends
    /// without verbatim file storage keep this default rejection.
    /// </summary>
    /// <param name="input">Exact bytes and optional display name.</param>
    /// <returns>The durable content-addressed file reference.</returns>
    ValueTask<FileAttachmentRef> SaveFileAsync(SaveFileAttachment input)
        => ValueTask.FromException<FileAttachmentRef>(new AttachmentException(
            AttachmentErrorCodes.FilesUnsupported,
            "The mounted attachment provider cannot store verbatim files."));

    /// <summary>
    /// 落盘一个 verbatim 文件，并在对象（含展示名别名）可见之前把真实对象 id 登记进
    /// <paramref name="protection"/>。默认实现只能先落盘再登记；本地 provider 覆写为
    /// 「先登记后发布」，去重命中旧对象时同样不会留下可被 GC 删除的窗口。
    /// </summary>
    /// <param name="input">精确字节与可选展示名。</param>
    /// <param name="protection">发布租约；null 表示本次调用没有引用回收需要保护。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>durable 文件引用。</returns>
    async ValueTask<FileAttachmentRef> SaveFileAsync(
        SaveFileAttachment input,
        IReferencePublicationLease? protection,
        CancellationToken cancellation = default)
    {
        var file = await SaveFileAsync(input).ConfigureAwait(false);
        if (protection is not null)
        {
            await protection.ProtectAsync(file.AttachmentId, cancellation).ConfigureAwait(false);
        }

        return file;
    }

    /// <summary>
    /// Durably commit one file byte-for-byte from bounded chunks. Providers must
    /// apply backpressure and must not collect the complete file in memory.
    /// Backends without streamed verbatim storage keep this default rejection.
    /// </summary>
    /// <param name="input">Ordered exact bytes, optional cancellation, and display name.</param>
    /// <returns>The durable content-addressed file reference.</returns>
    ValueTask<FileAttachmentRef> SaveFileStreamAsync(SaveFileStreamAttachment input)
        => ValueTask.FromException<FileAttachmentRef>(new AttachmentException(
            AttachmentErrorCodes.FilesUnsupported,
            "The mounted attachment provider cannot stream verbatim files."));

    /// <summary>
    /// 流式落盘一个 verbatim 文件，并在对象（含展示名别名）可见之前把真实对象 id 登记进
    /// <paramref name="protection"/>；语义与带保护的 <see cref="SaveFileAsync"/> 相同。
    /// </summary>
    /// <param name="input">有序精确字节、可选取消与展示名。</param>
    /// <param name="protection">发布租约；null 表示本次调用没有引用回收需要保护。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>durable 文件引用。</returns>
    async ValueTask<FileAttachmentRef> SaveFileStreamAsync(
        SaveFileStreamAttachment input,
        IReferencePublicationLease? protection,
        CancellationToken cancellation = default)
    {
        var file = await SaveFileStreamAsync(input).ConfigureAwait(false);
        if (protection is not null)
        {
            await protection.ProtectAsync(file.AttachmentId, cancellation).ConfigureAwait(false);
        }

        return file;
    }

    /// <summary>
    /// Read and verify one verbatim stored file as bounded chunks. Providers must
    /// not collect the complete file in memory. Backends without verbatim file
    /// reads keep this default rejection — like the upstream
    /// <c>async *readFileStream</c>, it rejects on the first enumeration step,
    /// not at call time.
    /// </summary>
    /// <param name="reference">Durable reference from the session log.</param>
    /// <param name="signal">Optional cancellation for backend reads and verification work.</param>
    /// <returns>Exact file bytes in order; integrity failures reject the iteration.</returns>
    IAsyncEnumerable<byte[]> ReadFileStreamAsync(FileAttachmentRef reference, CancellationToken signal = default)
        => AttachmentFileStreams.Unsupported(reference, signal);

    /// <summary>
    /// Locate the verbatim stored file object in the harness host filesystem.
    /// Pure path derivation — no I/O, matching upstream <c>fileHostPath</c>.
    /// </summary>
    /// <param name="reference">Durable file reference.</param>
    /// <returns>An absolute host path, or null when this backend is not host-file-backed.</returns>
    /// <exception cref="AttachmentException">The durable reference is invalid.</exception>
    string? FileHostPath(FileAttachmentRef reference) => null;

    /// <summary>
    /// Decode and durably commit one canonical base64 file upload. Empty input is
    /// a valid zero-byte file; non-canonical encodings reject as
    /// <see cref="AttachmentErrorCodes.InvalidFileBase64"/> before any storage
    /// operation. Shared entry for every RPC endpoint accepting file uploads.
    /// </summary>
    /// <param name="input">Base64-encoded upload and optional display name.</param>
    /// <returns>The durable content-addressed file reference.</returns>
    async ValueTask<FileAttachmentRef> AdmitEncodedFileAsync(EncodedFileAttachment input)
        => await SaveFileAsync(DecodeEncodedFile(input)).ConfigureAwait(false);

    /// <summary>
    /// 解码并落盘一个 canonical base64 文件，并在对象可见之前把真实对象 id 登记进
    /// <paramref name="protection"/>（语义与带保护的 <see cref="SaveFileAsync"/> 相同）。
    /// </summary>
    /// <param name="input">Base64 上传与可选展示名。</param>
    /// <param name="protection">发布租约；null 表示本次调用没有引用回收需要保护。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>durable 文件引用。</returns>
    async ValueTask<FileAttachmentRef> AdmitEncodedFileAsync(
        EncodedFileAttachment input,
        IReferencePublicationLease? protection,
        CancellationToken cancellation = default)
        => await SaveFileAsync(DecodeEncodedFile(input), protection, cancellation).ConfigureAwait(false);

    /// <summary>解码一个 canonical base64 文件载荷；空载荷合法，非 canonical 以稳定错误码拒绝。</summary>
    /// <param name="input">Base64 上传与可选展示名。</param>
    /// <returns>已解码的精确字节与展示名。</returns>
    private static SaveFileAttachment DecodeEncodedFile(EncodedFileAttachment input)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(input.Data);
        }
        catch (FormatException exception)
        {
            throw new AttachmentException(
                AttachmentErrorCodes.InvalidFileBase64,
                "File upload is not canonical base64.",
                exception);
        }

        if (!string.Equals(Convert.ToBase64String(decoded), input.Data, StringComparison.Ordinal))
        {
            throw new AttachmentException(
                AttachmentErrorCodes.InvalidFileBase64,
                "File upload is not canonical base64.");
        }

        return new SaveFileAttachment(decoded, input.Name);
    }

    /// <summary>
    /// Decode and durably commit one canonical base64 image batch. Every member is
    /// decoded before any storage operation; non-canonical or empty payloads reject
    /// as <see cref="AttachmentErrorCodes.InvalidImageBase64"/>. Shared entry for
    /// every surface accepting encoded image uploads — the upstream
    /// <c>admitEncodedImages</c> port.
    /// </summary>
    /// <param name="images">Base64-encoded uploads in caller order.</param>
    /// <param name="cancellation">Optional cancellation for the batch commit.</param>
    /// <returns>Durable image references in input order.</returns>
    ValueTask<ImmutableArray<AttachmentRef>> AdmitEncodedImagesAsync(
        IReadOnlyList<EncodedImageAttachment> images,
        CancellationToken cancellation = default)
        => AdmitEncodedImagesAsync(images, protection: null, cancellation);

    /// <summary>
    /// 解码一批 canonical base64 图片并准入，同时把每个真实落盘对象 id 登记进
    /// <paramref name="protection"/>（发布租约）。非法 base64 仍在任何存储操作之前以
    /// <see cref="AttachmentErrorCodes.InvalidImageBase64"/> 拒绝。
    /// </summary>
    /// <param name="images">按调用方顺序的 base64 图片批次。</param>
    /// <param name="protection">发布租约；null 表示本次调用没有引用回收需要保护。</param>
    /// <param name="cancellation">取消信号。</param>
    /// <returns>durable 图片引用，顺序与输入一致。</returns>
    async ValueTask<ImmutableArray<AttachmentRef>> AdmitEncodedImagesAsync(
        IReadOnlyList<EncodedImageAttachment> images,
        IReferencePublicationLease? protection,
        CancellationToken cancellation = default)
        => await AdmitAsync(DecodeEncodedImages(images), protection, cancellation).ConfigureAwait(false);

    /// <summary>解码一批 canonical base64 图片为存储输入；非法/空载荷以稳定错误码拒绝。</summary>
    /// <param name="images">按调用方顺序的 base64 图片批次。</param>
    /// <returns>与输入同序的已解码字节、媒体类型与展示名。</returns>
    private static AttachmentInput[] DecodeEncodedImages(IReadOnlyList<EncodedImageAttachment> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var inputs = new AttachmentInput[images.Count];
        for (var index = 0; index < images.Count; index++)
        {
            var image = images[index]
                ?? throw new ArgumentException("An encoded image batch cannot contain null.", nameof(images));
            byte[] decoded;
            if (image.Data.Length == 0)
            {
                throw new AttachmentException(
                    AttachmentErrorCodes.InvalidImageBase64,
                    "Image upload is not canonical base64.");
            }

            try
            {
                decoded = Convert.FromBase64String(image.Data);
            }
            catch (FormatException exception)
            {
                throw new AttachmentException(
                    AttachmentErrorCodes.InvalidImageBase64,
                    "Image upload is not canonical base64.",
                    exception);
            }

            if (!string.Equals(Convert.ToBase64String(decoded), image.Data, StringComparison.Ordinal))
            {
                throw new AttachmentException(
                    AttachmentErrorCodes.InvalidImageBase64,
                    "Image upload is not canonical base64.");
            }

            inputs[index] = new AttachmentInput(decoded, image.MediaType, image.Name);
        }

        return inputs;
    }

    /// <summary>
    /// Identify a failure emitted by this attachment capability by its stable
    /// code — the upstream <c>attachments.isAttachmentError</c> seam.
    /// </summary>
    /// <param name="error">Value caught from an attachment operation.</param>
    /// <returns>Whether the value is an attachment failure.</returns>
    bool IsAttachmentError(object? error) => AttachmentErrorCodes.IsAttachmentError(error);
}

/// <summary><see cref="IAttachmentStore"/> 默认成员的迭代器实现细节。</summary>
internal static class AttachmentFileStreams
{
    /// <summary>默认拒绝：像上游 async generator 一样把失败推迟到首个枚举步。</summary>
    internal static async IAsyncEnumerable<byte[]> Unsupported(
        FileAttachmentRef reference,
        [EnumeratorCancellation] CancellationToken signal)
    {
        signal.ThrowIfCancellationRequested();
        _ = reference;
        throw new AttachmentException(
            AttachmentErrorCodes.FilesUnsupported,
            "The mounted attachment provider cannot read verbatim files.");
#pragma warning disable CS0162 // yield 只为满足 async iterator 形状，语义上不可达
        yield break;
#pragma warning restore CS0162
    }
}
