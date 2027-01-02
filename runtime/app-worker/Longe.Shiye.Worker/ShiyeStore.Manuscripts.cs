using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Shiye.Worker;

/// <summary>M15 #339 Part 1, M15-12, M15-14, Shiye R-16 / R-17 / R-18.
/// Manuscript container persistence alongside notebooks under <c>manuscripts/&lt;manuscriptId&gt;.json</c>,
/// deep-copy creation from existing notebooks, ordered volumes, stable paragraph IDs,
/// worker-authoritative three-state provenance enforcement, and seamless integration with
/// <c>longe.resource.read@1</c> (including search &amp; code-point range read) and <c>longe.resource.write@1</c>.</summary>
internal sealed partial class ShiyeStore
{
    private static readonly HashSet<string> AllowedCoverColors = new(StringComparer.Ordinal)
    {
        "qingliu", "zhusha", "mosong", "zheshi", "ganqing", "suxuan"
    };

    private sealed class ManuscriptMeta
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Summary { get; set; } = "";
        public string CoverColor { get; set; } = "qingliu";
        public string? SourceBookId { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public int VolumeCount { get; set; }
        public bool HasLastPublished { get; set; }
        public string Sensitivity { get; set; } = "public";
        public string Digest { get; set; } = "";
    }

    private sealed class ManuscriptDoc
    {
        public int Schema { get; set; } = 2;
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Summary { get; set; } = "";
        public string CoverColor { get; set; } = "qingliu";
        public string? SourceBookId { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Sensitivity { get; set; } = "public";
        public List<VolumeDoc> Volumes { get; set; } = [];
        // 代定 (#339): keep only the current draft and one nullable slot for the last published snapshot (no diff history).
        public PublishedManuscriptDoc? LastPublished { get; set; }
        // M15-11 (#339 Part 2), Shiye R-22: last typeset check result; stale whenever ManuscriptDigest != current digest.
        public TypesetResultDoc? LastTypeset { get; set; }
        // M15-12 (#340), Shiye R-24: local publish receipt stored solely in Shiye (never in Workbench trajectory).
        public PublishReceiptDoc? PublishReceipt { get; set; }
    }

    private sealed class PublishReceiptGroupDoc
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class PublishReceiptDoc
    {
        public string? WorkId { get; set; }
        public int? Version { get; set; }
        public string RemoteVersionDigest { get; set; } = "";
        public string ManuscriptDigest { get; set; } = "";
        public string State { get; set; } = "";
        public string? UnknownStage { get; set; }
        public string? Reason { get; set; }
        public List<PublishReceiptGroupDoc> Groups { get; set; } = [];
        public string Url { get; set; } = "";
        public string DestinationOrigin { get; set; } = "";
        public string PublishedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }

    private sealed class TypesetResultDoc
    {
        public bool Ok { get; set; }
        public string ManuscriptDigest { get; set; } = "";
        public string FormatVersion { get; set; } = "";
        public string CheckedAt { get; set; } = "";
        public string DestinationId { get; set; } = "";
        public string DestinationOrigin { get; set; } = "";
        public string? AccountDisplayName { get; set; }
        public List<TypesetIssueDoc> Issues { get; set; } = [];
        public List<TypesetPreviewDoc> Previews { get; set; } = [];
    }

    private sealed class TypesetIssueDoc
    {
        public string VolumeId { get; set; } = "";
        public string VolumeTitle { get; set; } = "";
        public string Volume { get; set; } = "";
        public int Line { get; set; }
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public string Fix { get; set; } = "";
    }

    private sealed class TypesetPreviewDoc
    {
        public string VolumeId { get; set; } = "";
        public string VolumeTitle { get; set; } = "";
        public string Title { get; set; } = "";
        public string Script { get; set; } = "zh-Hans";
        public int Page { get; set; } = 1;
        public int Pages { get; set; } = 1;
        public string Html { get; set; } = "";
    }

    private sealed class PublishedManuscriptDoc
    {
        public string? RemoteWorkId { get; set; }
        public string? Version { get; set; }
        public string PublishedAt { get; set; } = "";
        public string Digest { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Summary { get; set; } = "";
        public string CoverColor { get; set; } = "qingliu";
        public List<VolumeDoc> Volumes { get; set; } = [];
    }

    private sealed class VolumeDoc
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public List<ParagraphDoc> Paragraphs { get; set; } = [];
    }

    private sealed class ParagraphDoc
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public string Provenance { get; set; } = ManuscriptProvenance.HumanWire;
    }

    private sealed class SaveVolumePayload
    {
        /// <summary>Set when a volume changed elsewhere and the text on screen is kept as a new one: the volume the
        /// paragraph numbers belong to.</summary>
        public string? SourceVolumeId { get; set; }
        public List<SaveParagraphInput>? Paragraphs { get; set; }
    }

    private sealed class SaveParagraphInput
    {
        public string? Id { get; set; }
        public string? Text { get; set; }
        public string? OriginOp { get; set; }
        public string[]? SourceIds { get; set; }
        public bool UserEdited { get; set; }
    }

    // ---- Resource read integration (longe.resource.read@1, #336 + #339) ----

    private JsonElement ListManuscriptItems(IndexDoc index, string containerId)
    {
        if (LoadManuscriptOrNull(index, containerId) is not { } ms)
            return Wire(new { container = (object?)null, items = Array.Empty<object>() });
        var container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
        var items = new List<object>();
        var room = ResourceRoom - Utf8WireBytes(container);
        foreach (var v in ms.Volumes)
        {
            var row = new { id = v.Id, title = v.Title, updatedAt = v.UpdatedAt, digest = VolumeDigest(ms.Id, v) };
            var size = Utf8WireBytes(row) + 1;
            if (room - size < 0 && items.Count > 0) break;
            room -= size;
            items.Add(row);
        }
        return Wire(new { container, items, sensitivity = NormalizeSensitivity(ms.Sensitivity) });
    }

    private JsonElement ReadManuscriptContainer(IndexDoc index, string containerId)
    {
        if (LoadManuscriptOrNull(index, containerId) is not { } ms)
            return Wire(new { container = (object?)null, items = Array.Empty<object>(), digest = "" });
        var container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
        var digest = ManuscriptDigest(ms);
        var items = new List<object>();
        var room = ResourceRoom - Utf8WireBytes(container) - 256;
        foreach (var v in ms.Volumes)
        {
            var body = VolumeBody(v);
            var volDigest = VolumeDigest(ms.Id, v);
            var excerpt = ClipExcerpt(body);
            var fullEntry = new
            {
                id = v.Id,
                title = v.Title,
                body,
                excerpt,
                updatedAt = v.UpdatedAt,
                digest = volDigest,
                truncated = (bool?)null
            };
            var fullSize = Utf8WireBytes(fullEntry) + 1;
            if (fullSize <= room)
            {
                room -= fullSize;
                items.Add(fullEntry);
                continue;
            }
            var overhead = Utf8WireBytes(new
            {
                id = v.Id,
                title = v.Title,
                body = "",
                excerpt = ClipRunes(excerpt, 200),
                updatedAt = v.UpdatedAt,
                digest = volDigest,
                truncated = true
            }) + 256;
            var availableForBody = Math.Max(0, room - overhead);
            var truncatedBody = availableForBody > 128
                ? TruncateBodyForWire(body, availableForBody)
                : TruncationNotice(body.Length);
            var clippedEntry = new
            {
                id = v.Id,
                title = v.Title,
                body = truncatedBody,
                excerpt = ClipRunes(excerpt, 200),
                updatedAt = v.UpdatedAt,
                digest = volDigest,
                truncated = (bool?)true
            };
            var clippedSize = Utf8WireBytes(clippedEntry) + 1;
            if (clippedSize > room && items.Count > 0) break;
            room -= clippedSize;
            items.Add(clippedEntry);
        }
        return Wire(new { container, items, digest, sensitivity = NormalizeSensitivity(ms.Sensitivity) });
    }

    private JsonElement ReadManuscriptItem(IndexDoc index, string containerId, string itemId, int startCp, int? endCp)
    {
        if (LoadManuscriptOrNull(index, containerId) is not { } ms)
            return Wire(new { container = (object?)null, item = (object?)null, digest = "" });
        var vol = ms.Volumes.FirstOrDefault(v => v.Id == itemId);
        if (vol == null)
            return Wire(new { container = (object?)null, item = (object?)null, digest = "" });

        var body = VolumeBody(vol);
        var container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
        var digest = VolumeDigest(ms.Id, vol);
        var contentDigest = ContentDigest(vol.Title, body);
        var excerpt = ClipExcerpt(body);
        var overhead = Utf8WireBytes(new
        {
            container,
            item = new
            {
                id = vol.Id,
                title = vol.Title,
                body = "",
                excerpt,
                updatedAt = vol.UpdatedAt,
                digest,
                contentDigest,
                truncated = true
            },
            digest,
            range = new { start = 0, end = 0 },
            totalLength = 0,
            nextStart = 0,
            sensitivity = NormalizeSensitivity(ms.Sensitivity)
        }) + 512;
        var bodyBudget = Math.Max(512, ResourceRoom - overhead);
        var (slice, actualStart, actualEnd, totalLength, nextStart) =
            SliceByCodePoints(body, startCp, endCp, bodyBudget);
        var truncated = actualStart > 0 || nextStart is not null;

        return Wire(new
        {
            container,
            item = new
            {
                id = vol.Id,
                title = vol.Title,
                body = slice,
                excerpt,
                updatedAt = vol.UpdatedAt,
                digest,
                contentDigest,
                truncated = truncated ? (bool?)true : null
            },
            digest,
            range = new { start = actualStart, end = actualEnd },
            totalLength,
            nextStart,
            sensitivity = NormalizeSensitivity(ms.Sensitivity)
        });
    }

    private JsonElement SearchManuscriptResource(IndexDoc index, string containerId, string query, int startVolIdx, int startCp)
    {
        if (LoadManuscriptOrNull(index, containerId) is not { } ms)
            return Wire(new { container = (object?)null, hits = Array.Empty<object>(), nextCursor = (string?)null });

        var container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
        var hits = new List<object>();
        string? nextCursor = null;
        var room = ResourceRoom - Utf8WireBytes(container) - 512;
        var queryCpLen = CountCodePoints(query);

        for (var volIdx = startVolIdx; volIdx < ms.Volumes.Count; volIdx++)
        {
            var vol = ms.Volumes[volIdx];
            var body = VolumeBody(vol);
            if (string.IsNullOrEmpty(body)) continue;

            var minCp = volIdx == startVolIdx ? startCp : 0;
            if (minCp == 0 && body.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;

            var cursorUtf16 = 0;
            var cursorCp = 0;
            if (!AdvanceToCodePoint(body, minCp, ref cursorUtf16, ref cursorCp)) continue;

            var volDigest = VolumeDigest(ms.Id, vol);
            var searchUtf16 = cursorUtf16;
            while (searchUtf16 < body.Length)
            {
                var foundUtf16 = body.IndexOf(query, searchUtf16, StringComparison.OrdinalIgnoreCase);
                if (foundUtf16 < 0) break;
                if (foundUtf16 > 0 && char.IsLowSurrogate(body[foundUtf16]) && char.IsHighSurrogate(body[foundUtf16 - 1]))
                {
                    searchUtf16 = foundUtf16 + 1;
                    continue;
                }

                AdvanceUtf16To(body, foundUtf16, ref cursorUtf16, ref cursorCp);
                var hitStartCp = cursorCp;
                var foundEndUtf16 = Math.Min(body.Length, foundUtf16 + query.Length);
                if (foundEndUtf16 < body.Length && char.IsLowSurrogate(body[foundEndUtf16]) && char.IsHighSurrogate(body[foundEndUtf16 - 1]))
                    foundEndUtf16++;
                AdvanceUtf16To(body, foundEndUtf16, ref cursorUtf16, ref cursorCp);
                var hitEndCp = Math.Max(hitStartCp + queryCpLen, cursorCp);

                var snippet = ExtractSentenceSnippet(body, foundUtf16, foundEndUtf16);
                var row = new
                {
                    itemId = vol.Id,
                    itemTitle = vol.Title,
                    start = hitStartCp,
                    end = hitEndCp,
                    snippet,
                    digest = volDigest
                };
                var rowSize = Utf8WireBytes(row) + 1;
                if (hits.Count >= MaxSearchHits || (room - rowSize < 0 && hits.Count > 0))
                {
                    nextCursor = $"{volIdx}:{hitStartCp}";
                    return Wire(new { container, hits, nextCursor, sensitivity = NormalizeSensitivity(ms.Sensitivity) });
                }
                room -= rowSize;
                hits.Add(row);
                searchUtf16 = foundEndUtf16;
            }
        }

        return Wire(new { container, hits, nextCursor, sensitivity = NormalizeSensitivity(ms.Sensitivity) });
    }

    // ---- Resource write integration (longe.resource.write@1, #338 + #339 R-17 / R-18) ----

    private JsonElement ProposeManuscriptWrite(
        IndexDoc index, string containerId, string itemId, string mode,
        string expectedDigest, string title, string proposedDigest)
    {
        var ms = LoadManuscriptOrNull(index, containerId);
        if (ms == null)
            return Wire(new { ok = false, code = "NOT_FOUND", detail = "未找到目标容器。" });

        var container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
        if (mode == "create")
        {
            if (ms.Volumes.Any(v => v.Id == itemId))
                return Wire(new { ok = false, code = "CONFLICT", container, detail = "目标分卷编号已存在。" });
            return Wire(new
            {
                ok = true,
                code = "OK",
                container,
                item = new { id = itemId, title, updatedAt = "", digest = "" },
                currentDigest = ""
            });
        }

        var vol = ms.Volumes.FirstOrDefault(v => v.Id == itemId);
        if (vol == null)
            return Wire(new { ok = false, code = "NOT_FOUND", container, detail = "未找到目标分卷。" });

        var body = VolumeBody(vol);
        var currentDigest = VolumeDigest(ms.Id, vol);
        var itemView = new { id = vol.Id, title = vol.Title, updatedAt = vol.UpdatedAt, digest = currentDigest };
        if (!string.Equals(currentDigest, expectedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "DIGEST_MISMATCH", container, item = itemView, currentDigest, detail = "分卷内容已变化，请重新读取后再提议。" });
        if (string.Equals(ContentDigest(vol.Title, body), proposedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "NO_CHANGE", container, item = itemView, currentDigest, detail = "改后内容与原卷完全一致，无需写入。" });

        return Wire(new { ok = true, code = "OK", container, item = itemView, currentDigest });
    }

    private JsonElement ApplyManuscriptWrite(
        IndexDoc index, string containerId, string itemId, string mode,
        string expectedDigest, string proposedDigest, string receiptId, string title, string body)
    {
        var ms = LoadManuscriptOrNull(index, containerId);
        if (ms == null)
            return Wire(new { ok = false, code = "NOT_FOUND", detail = "未找到目标容器。" });

        var ts = NowIso();
        string previousDigest;
        VolumeDoc vol;
        if (mode == "update")
        {
            var existing = ms.Volumes.FirstOrDefault(v => v.Id == itemId);
            if (existing == null)
                return Wire(new { ok = false, code = "NOT_FOUND", detail = "未找到目标分卷。" });
            previousDigest = VolumeDigest(ms.Id, existing);
            if (!string.Equals(previousDigest, expectedDigest, StringComparison.Ordinal))
            {
                var curContainer = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt };
                var curItem = new { id = existing.Id, title = existing.Title, updatedAt = existing.UpdatedAt, digest = previousDigest };
                return Wire(new { ok = false, code = "DIGEST_MISMATCH", container = curContainer, item = curItem, previousDigest, detail = "写入前分卷摘要已变化，已拒绝覆盖。" });
            }

            // R-17: Reconcile accepted model edits against existing paragraphs so unchanged paragraphs preserve
            // stable IDs & provenance, modified human paragraphs become model_edited, and new paragraphs become model.
            var oldStates = existing.Paragraphs
                .Select(p => new ParagraphState(p.Id, p.Text, ParseProvenance(p.Provenance)))
                .ToArray();
            var reconciled = ManuscriptProvenance.ReconcileAcceptedModelBody(oldStates, body, () => MakeId("p_"));
            existing.Title = title;
            existing.Paragraphs = reconciled
                .Select(p => new ParagraphDoc { Id = p.Id, Text = p.Text, Provenance = ManuscriptProvenance.Format(p.Provenance) })
                .ToList();
            existing.UpdatedAt = ts;
            vol = existing;
        }
        else
        {
            if (ms.Volumes.Any(v => v.Id == itemId))
                return Wire(new { ok = false, code = "CONFLICT", detail = "目标分卷编号已存在。" });
            previousDigest = "";
            var modelProv = ManuscriptProvenance.Format(ManuscriptProvenance.OnModelInsert(ProvenanceDiffDecision.Accepted)!.Value);
            var parts = ManuscriptProvenance.SplitCanonical(body);
            vol = new VolumeDoc
            {
                Id = itemId,
                Title = title,
                CreatedAt = ts,
                UpdatedAt = ts,
                Paragraphs = parts.Select(text => new ParagraphDoc { Id = MakeId("p_"), Text = text, Provenance = modelProv }).ToList()
            };
            ms.Volumes.Add(vol);
        }

        ms.UpdatedAt = ts;
        WriteManuscriptAtomic(ms);
        ReplaceManuscriptMeta(index, ms);
        index.AppliedReceipts ??= [];
        index.AppliedReceipts.Add(receiptId);
        if (index.AppliedReceipts.Count > MaxAppliedReceipts)
            index.AppliedReceipts.RemoveRange(0, index.AppliedReceipts.Count - MaxAppliedReceipts);
        index.Revision++;
        WriteIndexAtomic(index);
        WriteReadableAtomic(index);

        var newBody = VolumeBody(vol);
        var newDigest = VolumeDigest(ms.Id, vol);
        var contentDigest = ContentDigest(vol.Title, newBody);
        if (!string.Equals(contentDigest, proposedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "CONTENT_MISMATCH", previousDigest, newDigest, contentDigest, detail = "落盘内容与用户接受的摘要不一致。" });

        return Wire(new
        {
            ok = true,
            code = "OK",
            container = new { id = ms.Id, name = ms.Title, itemCount = ms.Volumes.Count, updatedAt = ms.UpdatedAt },
            item = new { id = vol.Id, title = vol.Title, updatedAt = vol.UpdatedAt, digest = newDigest },
            previousDigest,
            newDigest,
            contentDigest
        });
    }

    // ---- Page <-> Worker manuscript operations (<= 64 KiB per round-trip) ----

    private async Task<JsonElement> ManuscriptsAsync(int from, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var list = index.Manuscripts ?? [];
            var (rows, next) = Page(list, from, m => new
            {
                id = m.Id,
                title = m.Title,
                author = m.Author,
                summary = m.Summary,
                coverColor = m.CoverColor,
                sourceBookId = m.SourceBookId,
                createdAt = m.CreatedAt,
                updatedAt = m.UpdatedAt,
                volumeCount = m.VolumeCount,
                hasLastPublished = m.HasLastPublished,
                sensitivity = NormalizeSensitivity(m.Sensitivity)
            });
            return Wire(new { revision = index.Revision, manuscripts = rows, next });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> ManuscriptAsync(string manuscriptId, int from, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var (rows, next) = Page(ms.Volumes, from, v => VolumeSummaryWire(ms.Id, v));
            return Wire(new
            {
                revision = index.Revision,
                manuscript = ManuscriptWire(ms),
                volumes = rows,
                next
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> VolumeAsync(string manuscriptId, string volumeId, int from, CancellationToken stop)
    {
        if (!ValidId(manuscriptId) || !ValidId(volumeId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var vol = ms.Volumes.FirstOrDefault(v => v.Id == volumeId) ?? throw new Refusal("not_found");
            var (rows, next) = Page(vol.Paragraphs, from, p => new
            {
                id = p.Id,
                text = p.Text,
                provenance = ManuscriptProvenance.Format(ParseProvenance(p.Provenance))
            });
            return Wire(new
            {
                revision = index.Revision,
                volume = VolumeSummaryWire(ms.Id, vol),
                paragraphs = rows,
                next,
                totalParagraphs = vol.Paragraphs.Count
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> CreateManuscriptAsync(JsonElement input, CancellationToken stop)
    {
        var rawTitle = OptionalText(input, "title");
        var rawAuthor = OptionalText(input, "author");
        var rawSummary = OptionalText(input, "summary");
        var rawCover = OptionalText(input, "coverColor");
        var expectedRevision = RequiredLong(input, "revision");
        var coverColor = NormalizeCoverColor(rawCover);

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ts = NowIso();
            var ms = new ManuscriptDoc
            {
                Schema = 2,
                Id = MakeId("ms_"),
                Title = NormalizeManuscriptTitle(rawTitle),
                Author = NormalizeAuthor(rawAuthor),
                Summary = NormalizeSummary(rawSummary),
                CoverColor = coverColor,
                CreatedAt = ts,
                UpdatedAt = ts,
                Volumes =
                [
                    new VolumeDoc
                    {
                        Id = MakeId("vol_"),
                        Title = "第一卷",
                        CreatedAt = ts,
                        UpdatedAt = ts,
                        Paragraphs = []
                    }
                ],
                LastPublished = null
            };
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, manuscript = ManuscriptWire(ms) });
        }
        finally { gate.Release(); }
    }

    /// <summary>M15 #339 Part 1, S-23 / R-16. Creates a deep independent manuscript copy from an existing notebook.
    /// Editing the resulting manuscript never touches the source notebook.</summary>
    private async Task<JsonElement> CopyBookToManuscriptAsync(JsonElement input, CancellationToken stop)
    {
        var bookId = RequiredText(input, "bookId");
        var rawTitle = OptionalText(input, "title");
        var rawAuthor = OptionalText(input, "author");
        var rawSummary = OptionalText(input, "summary");
        var rawCover = OptionalText(input, "coverColor");
        var expectedRevision = RequiredLong(input, "revision");
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        var coverColor = NormalizeCoverColor(rawCover);

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            var ts = NowIso();
            var volumes = new List<VolumeDoc>(Math.Max(1, book.Notes.Count));
            if (book.Notes.Count == 0)
            {
                volumes.Add(new VolumeDoc
                {
                    Id = MakeId("vol_"),
                    Title = "第一卷",
                    CreatedAt = ts,
                    UpdatedAt = ts,
                    Paragraphs = []
                });
            }
            else
            {
                foreach (var note in book.Notes)
                {
                    var provenanceOf = NoteParagraphProvenance(note);
                    var normalizedBody = (note.Body ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                    var rawParts = ManuscriptProvenance.SplitCanonical(normalizedBody);
                    var paras = new List<ParagraphDoc>(rawParts.Length);
                    foreach (var part in rawParts)
                    {
                        foreach (var piece in SplitOversizedParagraph(part))
                        {
                            paras.Add(new ParagraphDoc
                            {
                                Id = MakeId("p_"),
                                Text = piece,
                                Provenance = ManuscriptProvenance.Format(provenanceOf(piece))
                            });
                        }
                    }
                    volumes.Add(new VolumeDoc
                    {
                        Id = MakeId("vol_"),
                        Title = NormalizeNoteTitle(note.Title),
                        CreatedAt = ts,
                        UpdatedAt = ts,
                        Paragraphs = paras
                    });
                }
            }

            var ms = new ManuscriptDoc
            {
                Schema = 2,
                Id = MakeId("ms_"),
                Title = NormalizeManuscriptTitle(string.IsNullOrWhiteSpace(rawTitle) ? book.Name : rawTitle),
                Author = NormalizeAuthor(rawAuthor),
                Summary = NormalizeSummary(rawSummary),
                CoverColor = coverColor,
                SourceBookId = book.Id,
                // D-130 / R-4, R-16. A copy starts with the notebook's lock and is independent afterwards.
                Sensitivity = NormalizeSensitivity(book.Sensitivity),
                CreatedAt = ts,
                UpdatedAt = ts,
                Volumes = volumes,
                LastPublished = null
            };
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, manuscript = ManuscriptWire(ms) });
        }
        finally { gate.Release(); }
    }

    /// <summary>R-17: what a paragraph copied out of a note is known to be. A note an accepted proposal wrote keeps
    /// that mark on every paragraph, because notes do not record it one by one. In a note taken from a conversation,
    /// text found in the captured answer is the model's; once such a note was edited, the rest may be a rewritten
    /// answer. Everything else, including notes from before the mark existed, counts as written by the user.</summary>
    private static Func<string, ParagraphProvenance> NoteParagraphProvenance(NoteDoc note)
    {
        const int Telling = 4; // Shorter text also turns up inside an answer by chance.
        var floor = note.Provenance == null ? ParagraphProvenance.Human : ParseProvenance(note.Provenance);
        var answers = (note.Capture?.Entries ?? [])
            .Where(e => e.Role == "answer" && !string.IsNullOrWhiteSpace(e.Text))
            .Select(e => e.Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim())
            .ToArray();
        var parts = answers.SelectMany(ManuscriptProvenance.SplitCanonical).Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
        var rest = answers.Length > 0 && note.Capture!.UserEdited ? ParagraphProvenance.ModelEdited : ParagraphProvenance.Human;
        return piece =>
        {
            var text = piece.Trim();
            if (text.Length == 0) return floor;
            var answered = parts.Any(t => t == text || (t.Length >= Telling && text.Contains(t, StringComparison.Ordinal))) ||
                (text.Length >= Telling && answers.Any(a => a.Contains(text, StringComparison.Ordinal)));
            return ManuscriptProvenance.Merge(floor, answered ? ParagraphProvenance.Model : rest);
        };
    }

    private async Task<JsonElement> SetManuscriptSensitivityAsync(string manuscriptId, string rawSensitivity, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        var normalized = rawSensitivity.Trim().ToLowerInvariant();
        if (normalized is not ("public" or "secret")) throw new Refusal("bad_input", "密级只支持 public 或 secret。");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (expectedRevision >= 0 && index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            ms.Sensitivity = normalized;
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                manuscript = ManuscriptWire(ms)
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> UpdateManuscriptAsync(JsonElement input, CancellationToken stop)
    {
        var manuscriptId = RequiredText(input, "manuscriptId");
        var rawTitle = OptionalText(input, "title");
        var rawAuthor = OptionalText(input, "author");
        var rawSummary = OptionalText(input, "summary");
        var rawCover = OptionalText(input, "coverColor");
        var expectedRevision = RequiredLong(input, "revision");
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        var coverColor = rawCover != null ? NormalizeCoverColor(rawCover) : null;

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            if (rawTitle != null) ms.Title = NormalizeManuscriptTitle(rawTitle);
            if (rawAuthor != null) ms.Author = NormalizeAuthor(rawAuthor);
            if (rawSummary != null) ms.Summary = NormalizeSummary(rawSummary);
            if (coverColor != null) ms.CoverColor = coverColor;
            ms.UpdatedAt = NowIso();
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, manuscript = ManuscriptWire(ms) });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DeleteManuscriptAsync(string manuscriptId, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var list = index.Manuscripts;
            if (list == null || list.RemoveAll(m => m.Id == manuscriptId) == 0)
                throw new Refusal("not_found");
            index.Revision++;
            WriteIndexAtomic(index);
            var path = ManuscriptPath(manuscriptId);
            if (File.Exists(path) && new FileInfo(path).LinkTarget == null) File.Delete(path);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> CreateVolumeAsync(string manuscriptId, string? rawTitle, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var ts = NowIso();
            var fallback = $"第 {ms.Volumes.Count + 1} 卷";
            var vol = new VolumeDoc
            {
                Id = MakeId("vol_"),
                Title = NormalizeNoteTitle(string.IsNullOrWhiteSpace(rawTitle) ? fallback : rawTitle),
                CreatedAt = ts,
                UpdatedAt = ts,
                Paragraphs = []
            };
            ms.Volumes.Add(vol);
            ms.UpdatedAt = ts;
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, volume = VolumeSummaryWire(ms.Id, vol) });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> SaveVolumeAsync(JsonElement input, CancellationToken stop)
    {
        var manuscriptId = RequiredText(input, "manuscriptId");
        var volumeId = RequiredText(input, "volumeId");
        var title = OptionalText(input, "title");
        var chunk = OptionalText(input, "chunk") ?? "";
        var offset = OptionalInt(input, "offset", 0);
        var total = OptionalInt(input, "total", chunk.Length);
        var uploadId = OptionalText(input, "uploadId");
        var commit = OptionalBool(input, "commit", true);
        var expectedRevision = RequiredLong(input, "revision");
        if (!ValidId(manuscriptId) || !ValidId(volumeId)) throw new Refusal("bad_id");
        if (offset < 0 || total < 0 || total > MaxNoteChars || offset + chunk.Length > total) throw new Refusal("bad_chunk");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            PruneUploads();
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var vol = ms.Volumes.FirstOrDefault(v => v.Id == volumeId) ?? throw new Refusal("not_found");

            string rawJson;
            if (commit && string.IsNullOrEmpty(uploadId) && offset == 0 && chunk.Length == total)
            {
                rawJson = chunk;
            }
            else
            {
                var (id, staged) = StageChunk(uploadId, manuscriptId, volumeId, offset, total, chunk);
                if (!commit)
                    return Wire(new { revision = index.Revision, uploadId = id });
                if (staged.Buffer.Length != staged.Total)
                    throw new Refusal("incomplete");
                rawJson = staged.Buffer.ToString();
                uploads.Remove(id);
            }

            SaveVolumePayload payload;
            try
            {
                payload = JsonSerializer.Deserialize<SaveVolumePayload>(rawJson, StrictReadJson)
                    ?? throw new InvalidDataException("null volume payload");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new Refusal("bad_input", "paragraphs");
            }
            if (payload.Paragraphs == null) throw new Refusal("bad_input", "paragraphs");

            // Authoritative disk lookup: never trust page to downgrade any non-human paragraph back to human (R-17).
            var diskById = vol.Paragraphs.ToDictionary(
                p => p.Id,
                p => new ParagraphState(p.Id, p.Text, ParseProvenance(p.Provenance)),
                StringComparer.Ordinal);
            var sourceById = diskById;
            if (!string.IsNullOrEmpty(payload.SourceVolumeId) && payload.SourceVolumeId != vol.Id)
            {
                sourceById = new Dictionary<string, ParagraphState>(diskById, StringComparer.Ordinal);
                foreach (var p in ms.Volumes.FirstOrDefault(v => v.Id == payload.SourceVolumeId)?.Paragraphs ?? [])
                    sourceById.TryAdd(p.Id, new ParagraphState(p.Id, p.Text, ParseProvenance(p.Provenance)));
            }
            // A paragraph that says it came from an existing one which cannot be found any more is not proof of human writing.
            ParagraphState Source(string id) => sourceById.TryGetValue(id, out var known)
                ? known
                : new ParagraphState(id, "", ParagraphProvenance.ModelEdited);
            var claimedIds = new HashSet<string>(StringComparer.Ordinal);
            var nextParagraphs = new List<ParagraphDoc>(payload.Paragraphs.Count);

            foreach (var incoming in payload.Paragraphs)
            {
                var text = (incoming.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                if (text.Contains('\0')) throw new Refusal("bad_input", "paragraph_text");
                if (Encoding.UTF8.GetByteCount(text) > MaxParagraphWireBytes)
                    throw new Refusal("paragraph_too_large", "单段文字超过 44 KiB，请拆段后再保存。");

                var sources = new List<ParagraphState>();
                var seenSrc = new HashSet<string>(StringComparer.Ordinal);
                if (incoming.SourceIds != null)
                {
                    foreach (var sid in incoming.SourceIds)
                    {
                        if (!string.IsNullOrEmpty(sid) && seenSrc.Add(sid)) sources.Add(Source(sid));
                    }
                }
                if (!string.IsNullOrEmpty(incoming.Id) && seenSrc.Add(incoming.Id)) sources.Add(Source(incoming.Id));

                var authoritativeProv = ManuscriptProvenance.ReconcileUserParagraph(
                    sources, incoming.OriginOp, text, incoming.UserEdited);

                // Paragraphs are joined by a blank line (R-17), so a blank line inside one makes it several. Stored
                // that way, what the model later reads and sends back still lines up with what is on disk.
                var pieces = ManuscriptProvenance.SplitCanonical(text.TrimEnd('\n'));
                string assignedId;
                if (!string.IsNullOrEmpty(incoming.Id) && ValidId(incoming.Id) &&
                    diskById.ContainsKey(incoming.Id) && claimedIds.Add(incoming.Id))
                {
                    assignedId = incoming.Id;
                }
                else
                {
                    assignedId = MakeId("p_");
                    claimedIds.Add(assignedId);
                }

                nextParagraphs.Add(new ParagraphDoc
                {
                    Id = assignedId,
                    Text = pieces.Length == 0 ? "" : pieces[0],
                    Provenance = ManuscriptProvenance.Format(authoritativeProv)
                });
                foreach (var piece in pieces.Skip(1))
                {
                    nextParagraphs.Add(new ParagraphDoc
                    {
                        Id = MakeId("p_"),
                        Text = piece,
                        Provenance = ManuscriptProvenance.Format(ManuscriptProvenance.Split(authoritativeProv).Right)
                    });
                }
            }

            var ts = NowIso();
            if (title != null) vol.Title = NormalizeNoteTitle(title);
            vol.Paragraphs = nextParagraphs;
            vol.UpdatedAt = ts;
            ms.UpdatedAt = ts;
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, volume = VolumeSummaryWire(ms.Id, vol) });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> ReorderVolumeAsync(string manuscriptId, string volumeId, int toIndex, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(manuscriptId) || !ValidId(volumeId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var currentIndex = ms.Volumes.FindIndex(v => v.Id == volumeId);
            if (currentIndex < 0) throw new Refusal("not_found");
            if (toIndex < 0 || toIndex >= ms.Volumes.Count) throw new Refusal("bad_index");
            if (toIndex != currentIndex)
            {
                var item = ms.Volumes[currentIndex];
                ms.Volumes.RemoveAt(currentIndex);
                ms.Volumes.Insert(toIndex, item);
                ms.UpdatedAt = NowIso();
                WriteManuscriptAtomic(ms);
                ReplaceManuscriptMeta(index, ms);
                index.Revision++;
                WriteIndexAtomic(index);
                WriteReadableAtomic(index);
            }
            var (rows, _) = Page(ms.Volumes, 0, v => VolumeSummaryWire(ms.Id, v));
            return Wire(new { revision = index.Revision, volumes = rows });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DeleteVolumeAsync(string manuscriptId, string volumeId, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(manuscriptId) || !ValidId(volumeId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var ms = LoadManuscriptRequired(index, manuscriptId);
            if (ms.Volumes.RemoveAll(v => v.Id == volumeId) == 0) throw new Refusal("not_found");
            ms.UpdatedAt = NowIso();
            WriteManuscriptAtomic(ms);
            ReplaceManuscriptMeta(index, ms);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision });
        }
        finally { gate.Release(); }
    }

    // ---- Disk persistence & readable export helpers for manuscripts ----

    private string ManuscriptPath(string manuscriptId) => Path.Combine(manuscriptsDir, manuscriptId + ".json");

    private ManuscriptDoc? LoadManuscriptOrNull(IndexDoc index, string manuscriptId)
    {
        if (index.Manuscripts == null || !index.Manuscripts.Any(m => m.Id == manuscriptId)) return null;
        var path = ManuscriptPath(manuscriptId);
        if (!File.Exists(path)) return null;
        try
        {
            ValidateRegularFile(path);
            var doc = JsonSerializer.Deserialize<ManuscriptDoc>(File.ReadAllBytes(path), StrictReadJson);
            if (doc is not { Schema: 2 } || doc.Id != manuscriptId || doc.Volumes == null) return null;
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ManuscriptDoc LoadManuscriptRequired(IndexDoc index, string manuscriptId)
    {
        if (index.Manuscripts == null || !index.Manuscripts.Any(m => m.Id == manuscriptId))
            throw new Refusal("not_found");
        var path = ManuscriptPath(manuscriptId);
        if (!File.Exists(path)) throw new Refusal("corrupted", manuscriptId);
        try
        {
            ValidateRegularFile(path);
            var doc = JsonSerializer.Deserialize<ManuscriptDoc>(File.ReadAllBytes(path), StrictReadJson)
                ?? throw new InvalidDataException("null manuscript");
            if (doc.Schema != 2 || doc.Id != manuscriptId || doc.Volumes == null)
                throw new InvalidDataException("bad manuscript");
            // An unreadable source mark is damage; it must not quietly turn into human writing (R-17).
            if (doc.Volumes.Any(v => v.Paragraphs == null || v.Paragraphs.Any(p => !ManuscriptProvenance.TryParse(p.Provenance, out _))))
                throw new InvalidDataException("bad provenance");
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new Refusal("corrupted", manuscriptId);
        }
    }

    private void WriteManuscriptAtomic(ManuscriptDoc ms)
    {
        EnsureDirectory(home);
        EnsureDirectory(manuscriptsDir);
        WriteAtomic(ManuscriptPath(ms.Id), JsonSerializer.SerializeToUtf8Bytes(ms, DiskJson));
    }

    private void AppendReadableManuscripts(IndexDoc index, StringBuilder sb)
    {
        if (index.Manuscripts == null || index.Manuscripts.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine("# 拾页书稿导出");
        sb.AppendLine();
        foreach (var meta in index.Manuscripts)
        {
            var ms = LoadManuscriptOrNull(index, meta.Id);
            if (ms == null) continue;
            sb.Append("## ").Append(ms.Title).Append(" (").Append(ms.Id).AppendLine(")");
            if (!string.IsNullOrEmpty(ms.Author)) sb.Append("署名：").AppendLine(ms.Author);
            if (!string.IsNullOrEmpty(ms.Summary)) sb.Append("简介：").AppendLine(ms.Summary);
            sb.Append("封面配色：").AppendLine(ms.CoverColor);
            sb.AppendLine();
            foreach (var vol in ms.Volumes)
            {
                sb.Append("### ").Append(vol.Title).Append(" (").Append(vol.Id).AppendLine(")");
                if (!string.IsNullOrEmpty(vol.UpdatedAt)) sb.Append("更新时间：").AppendLine(vol.UpdatedAt);
                sb.AppendLine();
                foreach (var p in vol.Paragraphs)
                {
                    var label = ParseProvenance(p.Provenance) switch
                    {
                        ParagraphProvenance.Model => "[模型写]",
                        ParagraphProvenance.ModelEdited => "[模型写经人修改]",
                        _ => "[人写]"
                    };
                    sb.Append(label).Append(' ').AppendLine(p.Text);
                    sb.AppendLine();
                }
                sb.AppendLine("---");
                sb.AppendLine();
            }
        }
    }

    private static ManuscriptMeta MetaOf(ManuscriptDoc ms) => new()
    {
        Id = ms.Id,
        Title = ms.Title,
        Author = ms.Author,
        Summary = ms.Summary,
        CoverColor = ms.CoverColor,
        SourceBookId = ms.SourceBookId,
        CreatedAt = ms.CreatedAt,
        UpdatedAt = ms.UpdatedAt,
        VolumeCount = ms.Volumes.Count,
        HasLastPublished = ms.LastPublished != null,
        Sensitivity = NormalizeSensitivity(ms.Sensitivity),
        Digest = ManuscriptDigest(ms)
    };

    private static void ReplaceManuscriptMeta(IndexDoc index, ManuscriptDoc ms)
    {
        index.Manuscripts ??= [];
        var meta = MetaOf(ms);
        var idx = index.Manuscripts.FindIndex(m => m.Id == ms.Id);
        if (idx >= 0) index.Manuscripts[idx] = meta;
        else index.Manuscripts.Add(meta);
    }

    private static object ManuscriptWire(ManuscriptDoc ms)
    {
        var currentDigest = ManuscriptDigest(ms);
        object? lastTypeset = null;
        if (ms.LastTypeset != null)
        {
            var lt = ms.LastTypeset;
            lastTypeset = new
            {
                ok = lt.Ok,
                stale = !string.Equals(lt.ManuscriptDigest, currentDigest, StringComparison.Ordinal),
                manuscriptDigest = lt.ManuscriptDigest,
                currentDigest,
                formatVersion = lt.FormatVersion,
                checkedAt = lt.CheckedAt,
                destinationId = lt.DestinationId,
                destinationOrigin = lt.DestinationOrigin,
                accountDisplayName = lt.AccountDisplayName,
                issueCount = lt.Issues?.Count ?? 0,
                previewCount = lt.Previews?.Count ?? 0
            };
        }
        object? publishReceipt = null;
        if (ms.PublishReceipt != null)
        {
            publishReceipt = PublishReceiptWire(ms.PublishReceipt, currentDigest);
        }
        return new
        {
            id = ms.Id,
            title = ms.Title,
            author = ms.Author,
            summary = ms.Summary,
            coverColor = ms.CoverColor,
            sourceBookId = ms.SourceBookId,
            createdAt = ms.CreatedAt,
            updatedAt = ms.UpdatedAt,
            volumeCount = ms.Volumes.Count,
            sensitivity = NormalizeSensitivity(ms.Sensitivity),
            digest = currentDigest,
            hasLastPublished = ms.LastPublished != null,
            lastPublishedAt = ms.LastPublished?.PublishedAt,
            lastPublishedVersion = ms.LastPublished?.Version,
            lastTypeset,
            publishReceipt
        };
    }

    private static object PublishReceiptWire(PublishReceiptDoc pr, string currentDigest) => new
    {
        workId = pr.WorkId,
        version = pr.Version,
        remoteVersionDigest = pr.RemoteVersionDigest,
        manuscriptDigest = pr.ManuscriptDigest,
        notCurrent = !string.IsNullOrEmpty(pr.ManuscriptDigest) &&
                     !string.Equals(pr.ManuscriptDigest, currentDigest, StringComparison.Ordinal),
        state = pr.State,
        unknownStage = pr.UnknownStage,
        reason = pr.Reason,
        groups = (pr.Groups ?? []).Select(g => new { id = g.Id, name = g.Name }).ToArray(),
        url = pr.Url,
        destinationOrigin = pr.DestinationOrigin,
        publishedAt = pr.PublishedAt,
        updatedAt = pr.UpdatedAt
    };

    private static object VolumeSummaryWire(string manuscriptId, VolumeDoc vol)
    {
        int human = 0, model = 0, modelEdited = 0;
        foreach (var p in vol.Paragraphs)
        {
            switch (ParseProvenance(p.Provenance))
            {
                case ParagraphProvenance.Model: model++; break;
                case ParagraphProvenance.ModelEdited: modelEdited++; break;
                default: human++; break;
            }
        }
        var body = VolumeBody(vol);
        return new
        {
            id = vol.Id,
            title = vol.Title,
            createdAt = vol.CreatedAt,
            updatedAt = vol.UpdatedAt,
            digest = VolumeDigest(manuscriptId, vol),
            length = body.Length,
            paragraphCount = vol.Paragraphs.Count,
            humanCount = human,
            modelCount = model,
            modelEditedCount = modelEdited
        };
    }

    private static ParagraphProvenance ParseProvenance(string? value) =>
        ManuscriptProvenance.TryParse(value, out var p) ? p : throw new Refusal("corrupted", "provenance");

    private static string VolumeBody(VolumeDoc vol) =>
        ManuscriptProvenance.JoinCanonical(vol.Paragraphs.Select(p => p.Text));

    private static string VolumeDigest(string manuscriptId, VolumeDoc vol) =>
        Sha256Hex(JsonSerializer.Serialize(new[] { manuscriptId, vol.Id, vol.Title, VolumeBody(vol), vol.UpdatedAt ?? "" }, WireJson));

    private static string ManuscriptDigest(ManuscriptDoc ms) =>
        Sha256Hex(JsonSerializer.Serialize(new object[]
        {
            ms.Id, ms.Title, ms.Author, ms.Summary, ms.CoverColor,
            ms.Volumes.Select(v => VolumeDigest(ms.Id, v)).ToArray()
        }, WireJson));

    private static string NormalizeManuscriptTitle(string? title)
    {
        var trimmed = (title ?? "").Trim();
        return trimmed.Length == 0 ? "未命名书稿" : ClipChars(trimmed, MaxManuscriptTitle);
    }

    private static string NormalizeAuthor(string? author)
    {
        var trimmed = (author ?? "").Trim();
        return trimmed.Length == 0 ? "" : ClipChars(trimmed, MaxManuscriptAuthor);
    }

    private static string NormalizeSummary(string? summary)
    {
        var trimmed = (summary ?? "").Trim();
        return trimmed.Length == 0 ? "" : ClipChars(trimmed, MaxManuscriptSummary);
    }

    private static string NormalizeCoverColor(string? color)
    {
        var trimmed = (color ?? "").Trim();
        if (trimmed.Length == 0) return "qingliu";
        if (!AllowedCoverColors.Contains(trimmed)) throw new Refusal("bad_color");
        return trimmed;
    }

    private static IEnumerable<string> SplitOversizedParagraph(string text)
    {
        const int maxBytes = 32 * 1024;
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            yield return text;
            yield break;
        }
        var from = 0;
        while (from < text.Length)
        {
            var (piece, next) = Piece(text, from, maxBytes);
            yield return piece;
            if (next == null) break;
            from = next.Value;
        }
    }

    // ---- M15-11 (#339 Part 2), Host R-94, Shiye R-21 / R-22: file-based typeset staging & result storage ----

    private static void CleanupTypesetStaging(string dir)
    {
        try
        {
            if (!Directory.Exists(dir) || new DirectoryInfo(dir).LinkTarget != null) return;
            foreach (var file in Directory.GetFiles(dir))
            {
                try
                {
                    if (new FileInfo(file).LinkTarget == null) File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>Host R-94, Shiye R-21. Writes the manuscript snapshot to a regular owner-only file strictly
    /// inside this worker's private directory and returns its relative path and SHA-256 digest for Host relay.
    /// The worker itself performs ZERO network requests.</summary>
    private async Task<JsonElement> StageManuscriptTypesetAsync(string manuscriptId, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var msDigest = ManuscriptDigest(ms);
            var payload = new
            {
                manuscriptId = ms.Id,
                manuscriptDigest = msDigest,
                title = ms.Title,
                author = ms.Author,
                volumes = ms.Volumes.Select(v => new
                {
                    id = v.Id,
                    title = v.Title,
                    markdown = VolumeBody(v),
                    digest = VolumeDigest(ms.Id, v)
                }).ToArray()
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, WireJson);
            if (bytes.Length > 1_048_576)
                throw new Refusal("too_large", "书稿超出单次 1 MiB 试排上限。");

            EnsureDirectory(home);
            EnsureDirectory(typesetStagingDir);
            var fileName = $"stage_{Guid.NewGuid():N}.json";
            var fullPath = Path.Combine(typesetStagingDir, fileName);
            WriteAtomic(fullPath, bytes);
            var fileDigest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return Wire(new
            {
                file = "typeset-staging/" + fileName,
                digest = fileDigest,
                bytes = bytes.Length,
                manuscriptDigest = msDigest
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>Shiye R-22. Persists a Host-relayed typeset result on the manuscript without changing
    /// <c>UpdatedAt</c> or volume timestamps so the manuscript digest stays identical.</summary>
    private async Task<JsonElement> SaveTypesetResultAsync(JsonElement input, CancellationToken stop)
    {
        var manuscriptId = RequiredText(input, "manuscriptId");
        var chunk = OptionalText(input, "chunk") ?? "";
        var offset = OptionalInt(input, "offset", 0);
        var total = OptionalInt(input, "total", chunk.Length);
        var uploadId = OptionalText(input, "uploadId");
        var commit = OptionalBool(input, "commit", true);
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        if (offset < 0 || total < 0 || total > MaxNoteChars || offset + chunk.Length > total)
            throw new Refusal("bad_chunk");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            PruneUploads();
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);

            string rawJson;
            if (commit && string.IsNullOrEmpty(uploadId) && offset == 0 && chunk.Length == total)
            {
                rawJson = chunk;
            }
            else
            {
                var (id, staged) = StageChunk(uploadId, manuscriptId, "__typeset__", offset, total, chunk);
                if (!commit)
                    return Wire(new { revision = index.Revision, uploadId = id });
                if (staged.Buffer.Length != staged.Total)
                    throw new Refusal("incomplete");
                rawJson = staged.Buffer.ToString();
                uploads.Remove(id);
            }

            TypesetResultDoc parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<TypesetResultDoc>(rawJson, StrictReadJson)
                    ?? throw new InvalidDataException("null typeset result");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new Refusal("bad_input", "typeset_result");
            }
            parsed.Issues ??= [];
            parsed.Previews ??= [];
            ms.LastTypeset = parsed;
            WriteManuscriptAtomic(ms);
            var currentDigest = ManuscriptDigest(ms);
            return Wire(new
            {
                ok = true,
                revision = index.Revision,
                stale = !string.Equals(parsed.ManuscriptDigest, currentDigest, StringComparison.Ordinal)
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>Shiye R-22. Reads the stored typeset result for a manuscript, dynamically computing <c>stale</c>
    /// against the current manuscript digest and paging preview HTML within the 64 KiB worker message limit.</summary>
    private async Task<JsonElement> TypesetResultAsync(string manuscriptId, string? volumeId, int from, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var currentDigest = ManuscriptDigest(ms);
            if (ms.LastTypeset == null)
            {
                return Wire(new
                {
                    revision = index.Revision,
                    hasResult = false,
                    stale = false,
                    currentDigest
                });
            }
            var lt = ms.LastTypeset;
            var stale = !string.Equals(lt.ManuscriptDigest, currentDigest, StringComparison.Ordinal);
            var previews = lt.Previews ?? [];
            var targetPreview = !string.IsNullOrEmpty(volumeId)
                ? previews.FirstOrDefault(p => p.VolumeId == volumeId)
                : previews.FirstOrDefault();

            var issues = lt.Issues ?? [];
            var issueRows = new List<object>();
            var issueBudget = 20 * 1024;
            if (from == 0)
            {
                foreach (var iss in issues)
                {
                    var row = new
                    {
                        volumeId = iss.VolumeId,
                        volumeTitle = iss.VolumeTitle,
                        volume = iss.Volume,
                        line = iss.Line,
                        code = iss.Code,
                        message = iss.Message,
                        fix = iss.Fix
                    };
                    var sz = Utf8WireBytes(row) + 1;
                    if (issueBudget - sz < 0 && issueRows.Count > 0) break;
                    issueBudget -= sz;
                    issueRows.Add(row);
                }
            }

            var previewMeta = previews.Select(p => new
            {
                volumeId = p.VolumeId,
                volumeTitle = p.VolumeTitle,
                title = p.Title,
                script = p.Script,
                page = p.Page,
                pages = p.Pages
            }).ToArray();

            var html = targetPreview?.Html ?? "";
            var htmlBudget = from == 0 ? 22 * 1024 : TextRoom;
            var (htmlChunk, next) = Piece(html, from, htmlBudget);
            return Wire(new
            {
                revision = index.Revision,
                hasResult = true,
                ok = lt.Ok,
                stale,
                manuscriptDigest = lt.ManuscriptDigest,
                currentDigest,
                formatVersion = lt.FormatVersion,
                checkedAt = lt.CheckedAt,
                destinationId = lt.DestinationId,
                destinationOrigin = lt.DestinationOrigin,
                accountDisplayName = lt.AccountDisplayName,
                issues = from == 0 ? issueRows : null,
                issueCount = issues.Count,
                previews = from == 0 ? previewMeta : null,
                previewVolumeId = targetPreview?.VolumeId,
                previewHtml = htmlChunk,
                next,
                totalLength = html.Length
            });
        }
        finally { gate.Release(); }
    }

    // ---- M15-12 (#340), Host R-96..R-97, Shiye R-23..R-24: offline publish staging, live digest check & receipt storage ----

    /// <summary>Host R-96, Shiye R-23. Stages full manuscript publish package (with per-paragraph provenance,
    /// last typeset status, and existing receipt) to an owner-only regular file inside this worker's private directory.
    /// Rejects packages > 1 MiB without splitting. Worker performs ZERO network requests.</summary>
    private async Task<JsonElement> StageManuscriptPublishAsync(string manuscriptId, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var msDigest = ManuscriptDigest(ms);
            var payload = new
            {
                manuscriptId = ms.Id,
                manuscriptDigest = msDigest,
                title = ms.Title,
                author = ms.Author,
                summary = ms.Summary,
                coverColor = ms.CoverColor,
                lastTypeset = ms.LastTypeset == null ? null : new
                {
                    ok = ms.LastTypeset.Ok,
                    manuscriptDigest = ms.LastTypeset.ManuscriptDigest,
                    formatVersion = ms.LastTypeset.FormatVersion,
                    checkedAt = ms.LastTypeset.CheckedAt,
                    issueCount = ms.LastTypeset.Issues?.Count ?? 0
                },
                publishReceipt = ms.PublishReceipt == null ? null : new
                {
                    workId = ms.PublishReceipt.WorkId,
                    version = ms.PublishReceipt.Version,
                    remoteVersionDigest = ms.PublishReceipt.RemoteVersionDigest,
                    manuscriptDigest = ms.PublishReceipt.ManuscriptDigest,
                    state = ms.PublishReceipt.State,
                    unknownStage = ms.PublishReceipt.UnknownStage,
                    reason = ms.PublishReceipt.Reason,
                    groups = (ms.PublishReceipt.Groups ?? []).Select(g => new { id = g.Id, name = g.Name }).ToArray(),
                    url = ms.PublishReceipt.Url,
                    destinationOrigin = ms.PublishReceipt.DestinationOrigin,
                    publishedAt = ms.PublishReceipt.PublishedAt,
                    updatedAt = ms.PublishReceipt.UpdatedAt
                },
                volumes = ms.Volumes.Select(v => new
                {
                    id = v.Id,
                    title = v.Title,
                    digest = VolumeDigest(ms.Id, v),
                    markdown = VolumeBody(v),
                    paragraphs = v.Paragraphs.Select(p => new
                    {
                        id = p.Id,
                        text = p.Text,
                        provenance = ManuscriptProvenance.Format(ParseProvenance(p.Provenance))
                    }).ToArray()
                }).ToArray()
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, WireJson);
            if (bytes.Length > 1_048_576)
                throw new Refusal("too_large", "整份书稿超过单次 1 MiB 发布上限，未做拆分。");

            EnsureDirectory(home);
            EnsureDirectory(typesetStagingDir);
            var fileName = $"pub_{Guid.NewGuid():N}.json";
            var fullPath = Path.Combine(typesetStagingDir, fileName);
            WriteAtomic(fullPath, bytes);
            var fileDigest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return Wire(new
            {
                file = "typeset-staging/" + fileName,
                digest = fileDigest,
                bytes = bytes.Length,
                manuscriptDigest = msDigest
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>Host R-96, R-97. Lightweight read-only snapshot of live manuscript digest, typeset status,
    /// title, and stored publish receipt for pre-send edit detection and reconciliation.</summary>
    private async Task<JsonElement> ManuscriptPublishDigestAsync(string manuscriptId, CancellationToken stop)
    {
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var currentDigest = ManuscriptDigest(ms);
            return Wire(new
            {
                manuscriptId = ms.Id,
                title = ms.Title,
                author = ms.Author,
                manuscriptDigest = currentDigest,
                volumeCount = ms.Volumes.Count,
                typesetOk = ms.LastTypeset is { Ok: true } && (ms.LastTypeset.Issues?.Count ?? 0) == 0,
                typesetDigest = ms.LastTypeset?.ManuscriptDigest ?? "",
                publishReceipt = ms.PublishReceipt == null ? null : PublishReceiptWire(ms.PublishReceipt, currentDigest)
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>Shiye R-24. Persists the publish receipt locally in Shiye (never in Workbench trajectory)
    /// without altering manuscript timestamps so <c>ManuscriptDigest</c> stays stable.</summary>
    private async Task<JsonElement> SavePublishReceiptAsync(JsonElement input, CancellationToken stop)
    {
        var manuscriptId = RequiredText(input, "manuscriptId");
        var clear = OptionalBool(input, "clear", false);
        var updateLastPublished = OptionalBool(input, "updateLastPublished", false);
        if (!ValidId(manuscriptId)) throw new Refusal("bad_id");

        PublishReceiptDoc? incoming = null;
        if (!clear)
        {
            if (!input.TryGetProperty("receipt", out var recEl) || recEl.ValueKind != JsonValueKind.Object)
                throw new Refusal("bad_input", "receipt");
            try
            {
                incoming = JsonSerializer.Deserialize<PublishReceiptDoc>(recEl.GetRawText(), StrictReadJson)
                    ?? throw new InvalidDataException("null receipt");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new Refusal("bad_input", "receipt");
            }
            incoming.Groups ??= [];
        }

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var ms = LoadManuscriptRequired(index, manuscriptId);
            var currentDigest = ManuscriptDigest(ms);
            ms.PublishReceipt = clear ? null : incoming;
            // Only the text in hand is known. If it was edited after this submission, an earlier snapshot of that very
            // submission stays, and the new text must not be filed under the published digest.
            if (updateLastPublished && incoming != null &&
                (string.IsNullOrEmpty(incoming.ManuscriptDigest) ||
                 string.Equals(incoming.ManuscriptDigest, currentDigest, StringComparison.Ordinal)))
            {
                ms.LastPublished = new PublishedManuscriptDoc
                {
                    RemoteWorkId = incoming.WorkId,
                    Version = incoming.Version is { } v ? $"v{v}" : null,
                    PublishedAt = !string.IsNullOrEmpty(incoming.PublishedAt) ? incoming.PublishedAt : NowIso(),
                    Digest = !string.IsNullOrEmpty(incoming.ManuscriptDigest) ? incoming.ManuscriptDigest : currentDigest,
                    Title = ms.Title,
                    Author = ms.Author,
                    Summary = ms.Summary,
                    CoverColor = ms.CoverColor,
                    Volumes = ms.Volumes.Select(v => new VolumeDoc
                    {
                        Id = v.Id,
                        Title = v.Title,
                        CreatedAt = v.CreatedAt,
                        UpdatedAt = v.UpdatedAt,
                        Paragraphs = v.Paragraphs.Select(p => new ParagraphDoc
                        {
                            Id = p.Id,
                            Text = p.Text,
                            Provenance = p.Provenance
                        }).ToList()
                    }).ToList()
                };
                ReplaceManuscriptMeta(index, ms);
                WriteIndexAtomic(index);
            }
            WriteManuscriptAtomic(ms);
            return Wire(new
            {
                ok = true,
                revision = index.Revision,
                publishReceipt = ms.PublishReceipt == null ? null : PublishReceiptWire(ms.PublishReceipt, currentDigest)
            });
        }
        finally { gate.Release(); }
    }
}
