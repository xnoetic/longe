using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11, D-102 (3A), Memory R-1, R-2, R-5, S-1, S-2, S-6, A-1, A-3, A-9, A-12 (#210, #216).
// Zero-dependency deterministic lexical retriever (BM25/IDF + CJK bigrams + category half-life decay
// + desktop current-project boost + deterministic tie-break) with optional sensitivity-gated vector RRF fusion.

public sealed class LexicalMemoryRetriever(
    IMemoryStorePort store,
    IEmbeddingProviderPort? embeddingProvider = null,
    TimeProvider? timeProvider = null,
    int maxCircuitBreakerFailures = LexicalMemoryRetriever.CircuitBreakerFailureThreshold,
    int circuitOpenSeconds = 60) : IMemoryRetrieverPort
{
    public const double DefaultBm25K1 = 1.2;
    public const double DefaultBm25B = 0.75;
    public const double ContextLessonHalfLifeDays = 180.0;
    public const double StatusHalfLifeDays = 14.0;
    public const double CurrentProjectScopeBoost = 1.25;
    public const double CjkBigramTermWeight = 1.6;
    public const double CjkUnigramOnlyPenalty = 0.35;
    public const int RrfConstantK = 60;
    public const int CircuitBreakerFailureThreshold = 3;
    public static readonly TimeSpan CircuitBreakerCooldown = TimeSpan.FromSeconds(60);

    private readonly IMemoryStorePort store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IEmbeddingProviderPort? embeddingProvider = embeddingProvider;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly int circuitBreakerFailureThreshold = Math.Max(1, maxCircuitBreakerFailures);
    private readonly TimeSpan circuitBreakerCooldown = TimeSpan.FromSeconds(Math.Clamp(circuitOpenSeconds, 1, 3600));

    private readonly object breakerLock = new();
    private int consecutiveVectorFailures;
    private DateTimeOffset? vectorCircuitOpenUntilUtc;

    public async Task<MemoryRetrievalResult> RetrieveAsync(
        MemoryRetrievalRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // R-1 §3: Incognito sessions NEVER read or retrieve personal memory.
        if (request.SessionIncognito || request.TopK <= 0)
        {
            return new MemoryRetrievalResult([], SkippedHighSensitivityCount: 0);
        }

        var nowUtc = request.AsOfUtc ?? clock.GetUtcNow();

        // Step 1: Fetch partition records and apply hard partition + status + sensitivity filters.
        var allCandidates = await store.ListMemoriesAsync(
            new MemoryQueryFilter(
                OwnerPartition: request.ActorPartition,
                IncludeArchived: false,
                IncludeAllDesktopScopes: false),
            ct).ConfigureAwait(false);

        var eligible = new List<MemoryRecord>(allCandidates.Count);
        var skippedHighSensitivityIds = new List<string>();

        foreach (var record in allCandidates)
        {
            var recordPartition = record.ToPartition(request.ActorPartition.HostKind);

            // R-1: Hard partition & desktop project isolation (never soft-demote other projects).
            if (!MemoryPolicyDecisions.CanAccessPartition(
                    request.ActorPartition,
                    recordPartition,
                    MemoryOp.Read,
                    incognito: request.SessionIncognito,
                    crossClientSessionRead: false,
                    allowCrossProjectArchiveSearch: false))
            {
                continue;
            }

            // R-2 §3: Strictly Active only (`PendingCandidate` & `ArchivedSuperseded` hard excluded).
            if (!MemoryPolicyDecisions.IsStatusInjectable(record.Status))
                continue;

            if (request.ExcludePinned && record.Pinned)
                continue;

            if (request.ExcludeMemoryIds is not null && request.ExcludeMemoryIds.Contains(record.MemoryId))
                continue;

            // R-4 / R-5: Hard sensitivity watermark filter; track unique skipped IDs for UI notification.
            if (!SensitivityPolicy.AllowsEgress(record.SensitivityLevel, request.TargetModelMaxLevel))
            {
                skippedHighSensitivityIds.Add(record.MemoryId);
                continue;
            }

            eligible.Add(record);
        }

        if (eligible.Count == 0)
            return new MemoryRetrievalResult([], skippedHighSensitivityIds.Count, SkippedHighSensitivityMemoryIds: skippedHighSensitivityIds);

        // Step 2: Zero-dependency lexical BM25 scoring with category half-life decay & project boost.
        var queryTokens = MemoryTokenizer.Tokenize(request.QueryText);
        var lexicalRanked = ScoreLexically(request.ActorPartition, eligible, queryTokens, nowUtc);

        // Step 3: Optional sensitivity-gated semantic vector enhancement (F-5, R-5 §2, A-12).
        var usedVector = false;
        var vectorFallback = false;
        Dictionary<string, double>? vectorScores = null;

        if (embeddingProvider is not null && !string.IsNullOrWhiteSpace(request.QueryText))
        {
            var canQueryVector = MemoryPolicyDecisions.CanEgressEmbeddingQuery(
                request.SessionWatermark,
                request.CurrentTurnUserInputSensitivity,
                request.CurrentTurnMaxAttachmentSensitivity,
                embeddingProvider.MaxSensitivity);

            if (canQueryVector)
            {
                var (scores, succeeded, tripped) = await TryScoreVectorsAsync(
                    request.ActorPartition,
                    request.QueryText,
                    eligible,
                    nowUtc,
                    ct).ConfigureAwait(false);

                if (succeeded && scores is not null && scores.Count > 0)
                {
                    vectorScores = scores;
                    usedVector = true;
                }
                else if (tripped)
                {
                    vectorFallback = true;
                }
            }
        }

        // Step 4: Merge lexical & optional vector rankings (RRF) or return pure lexical hits.
        IReadOnlyList<ScoredMemoryHit> finalHits;
        if (usedVector && vectorScores is not null)
        {
            finalHits = FuseWithRrf(request.ActorPartition, eligible, lexicalRanked, vectorScores, nowUtc, request.TopK);
        }
        else
        {
            // R-5 §1 / A-9: Zero lexical match returns empty list (do NOT stuff unrelated memories).
            finalHits = lexicalRanked
                .Take(request.TopK)
                .ToArray();
        }

        return new MemoryRetrievalResult(
            Hits: finalHits,
            SkippedHighSensitivityCount: skippedHighSensitivityIds.Count,
            UsedVectorEnhancement: usedVector,
            VectorFallbackTriggered: vectorFallback,
            SkippedHighSensitivityMemoryIds: skippedHighSensitivityIds);
    }

    /// <summary>
    /// Pure deterministic lexical scoring engine exposed for direct unit testing and archive search reuse.
    /// </summary>
    public static IReadOnlyList<ScoredMemoryHit> ScoreLexically(
        MemoryPartition actorPartition,
        IReadOnlyList<MemoryRecord> corpus,
        IReadOnlyList<string> queryTokens,
        DateTimeOffset nowUtc)
    {
        if (corpus.Count == 0 || queryTokens.Count == 0)
            return [];

        // Check whether the original query contained multi-char CJK or ASCII BEFORE removing stopword bigrams
        // (e.g. "继续" has bigram "继续" which is a chitchat stopword; its leftover unigrams "继"+"续" must NOT bypass strong-match gating!).
        var rawQueryHasBigram = queryTokens.Any(MemoryTokenizer.IsCjkBigram);
        var rawQueryHasAscii = queryTokens.Any(t => t.Length > 0 && !MemoryTokenizer.IsCjkChar(t[0]));

        var uniqueQueryTerms = queryTokens
            .Distinct(StringComparer.Ordinal)
            .Where(t => !MemoryTokenizer.IsQueryStopToken(t))
            .ToArray();
        if (uniqueQueryTerms.Length == 0)
            return [];

        var queryHasBigram = rawQueryHasBigram;
        var queryHasAscii = rawQueryHasAscii;

        // Tokenize documents and compute partition document frequencies (DF) and average length.
        var docTermFreqs = new Dictionary<string, int>[corpus.Count];
        var docLengths = new int[corpus.Count];
        var docFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        long totalLength = 0;

        for (var i = 0; i < corpus.Count; i++)
        {
            var tokens = MemoryTokenizer.ParseOrTokenize(corpus[i].TokensText, corpus[i].Content);
            docLengths[i] = tokens.Count;
            totalLength += tokens.Count;

            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tok in tokens)
                tf[tok] = tf.GetValueOrDefault(tok) + 1;
            docTermFreqs[i] = tf;

            foreach (var term in tf.Keys)
                docFreq[term] = docFreq.GetValueOrDefault(term) + 1;
        }

        var avgDocLen = totalLength > 0 ? (double)totalLength / corpus.Count : 1.0;
        var docCount = corpus.Count;
        var hits = new List<ScoredMemoryHit>(corpus.Count);

        for (var i = 0; i < corpus.Count; i++)
        {
            var tf = docTermFreqs[i];
            if (tf.Count == 0) continue;

            var docLen = Math.Max(1, docLengths[i]);
            var bm25 = 0.0;
            var matchedStrongTerm = false;
            var matchedCjkUnigramCount = 0;

            foreach (var qTerm in uniqueQueryTerms)
            {
                if (!tf.TryGetValue(qTerm, out var freq) || freq <= 0)
                    continue;

                var df = docFreq.GetValueOrDefault(qTerm, 1);
                var idf = Math.Log(1.0 + (docCount - df + 0.5) / (df + 0.5));
                var tfNorm = (freq * (DefaultBm25K1 + 1.0)) /
                             (freq + DefaultBm25K1 * (1.0 - DefaultBm25B + DefaultBm25B * (docLen / avgDocLen)));

                double termWeight;
                if (MemoryTokenizer.IsCjkBigram(qTerm))
                {
                    termWeight = CjkBigramTermWeight;
                    matchedStrongTerm = true;
                }
                else if (qTerm.Length == 1 && MemoryTokenizer.IsCjkChar(qTerm[0]))
                {
                    termWeight = 0.5;
                    matchedCjkUnigramCount++;
                }
                else
                {
                    termWeight = 1.25;
                    matchedStrongTerm = true;
                }

                bm25 += idf * tfNorm * termWeight;
            }

            if (bm25 <= 0.0)
                continue;

            // Suppress accidental CJK unigram noise (Probe P9 / A-9):
            // When the query contains CJK bigrams or ASCII terms, require at least one strong match
            // (a non-stopword CJK bigram or ASCII token), or at least 3 distinct non-stopword CJK unigrams.
            if (!matchedStrongTerm && (queryHasBigram || queryHasAscii))
            {
                if (matchedCjkUnigramCount < 3)
                    continue;
                bm25 *= CjkUnigramOnlyPenalty;
            }

            var record = corpus[i];
            var decay = ComputeCategoryDecay(record.Category, record.UpdatedAtUtc, nowUtc);
            var scopeBoost = ComputeScopeBoost(actorPartition, record);
            var finalScore = RoundDeterministic(bm25 * decay * scopeBoost);

            if (finalScore > 0.0)
                hits.Add(new ScoredMemoryHit(record, finalScore, RoundDeterministic(bm25)));
        }

        // R-5 §1: Deterministic ordering: score DESC, updated_at_utc DESC, memory_id ASC.
        hits.Sort(CompareHitsDeterministically);
        return hits;
    }

    public static double ComputeCategoryDecay(MemoryCategory category, DateTimeOffset updatedAtUtc, DateTimeOffset nowUtc)
    {
        if (category == MemoryCategory.Preference)
            return 1.0;

        var ageDays = Math.Max(0.0, (nowUtc - updatedAtUtc).TotalDays);
        var halfLife = category == MemoryCategory.Status ? StatusHalfLifeDays : ContextLessonHalfLifeDays;
        return Math.Pow(2.0, -ageDays / halfLife);
    }

    public static double ComputeScopeBoost(MemoryPartition actorPartition, MemoryRecord record)
    {
        if (actorPartition.HostKind == MemoryHostKind.Desktop &&
            actorPartition.ScopeKind == MemoryScopeKind.Project &&
            record.ScopeKind == MemoryScopeKind.Project &&
            string.Equals(actorPartition.NormalizedScopeId, record.ScopeId, StringComparison.Ordinal))
        {
            return CurrentProjectScopeBoost;
        }

        return 1.0;
    }

    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
            return 0.0;

        double dot = 0.0, normA = 0.0, normB = 0.0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        if (normA <= 0.0 || normB <= 0.0)
            return 0.0;

        return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    private async Task<(Dictionary<string, double>? Scores, bool Succeeded, bool FallbackTripped)> TryScoreVectorsAsync(
        MemoryPartition actorPartition,
        string queryText,
        IReadOnlyList<MemoryRecord> eligible,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        if (embeddingProvider is null)
            return (null, false, false);

        lock (breakerLock)
        {
            if (vectorCircuitOpenUntilUtc.HasValue && nowUtc < vectorCircuitOpenUntilUtc.Value)
                return (null, false, true);
        }

        float[]? queryVector;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(embeddingProvider.Timeout > TimeSpan.Zero
                ? embeddingProvider.Timeout
                : TimeSpan.FromMilliseconds(800));

            queryVector = await embeddingProvider.EmbedAsync(queryText, timeoutCts.Token).ConfigureAwait(false);
            if (queryVector is null || queryVector.Length != embeddingProvider.VectorDim)
            {
                RecordVectorFailure(nowUtc);
                return (null, false, true);
            }

            ResetVectorCircuit();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            RecordVectorFailure(nowUtc);
            return (null, false, true);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            RecordVectorFailure(nowUtc);
            return (null, false, true);
        }

        // R-5 §2: Strictly query vectors matching the active (provider, modelId, vectorDim) triple!
        var storedVectors = await store.ListActiveVectorsAsync(
            actorPartition,
            embeddingProvider.ProviderId,
            embeddingProvider.ModelId,
            embeddingProvider.VectorDim,
            ct).ConfigureAwait(false);

        if (storedVectors.Count == 0)
            return (null, false, false);

        var eligibleById = eligible.ToDictionary(m => m.MemoryId, StringComparer.Ordinal);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var vec in storedVectors)
        {
            if (!eligibleById.TryGetValue(vec.MemoryId, out var mem))
                continue;

            // Strict version/dimension & content digest verification (R-5 §2).
            if (!string.Equals(vec.EmbeddingProvider, embeddingProvider.ProviderId, StringComparison.Ordinal) ||
                !string.Equals(vec.EmbeddingModelId, embeddingProvider.ModelId, StringComparison.Ordinal) ||
                vec.VectorDim != embeddingProvider.VectorDim ||
                vec.Vector.Length != embeddingProvider.VectorDim ||
                !string.Equals(vec.ContentSha256, mem.ContentSha256, StringComparison.Ordinal))
            {
                continue;
            }

            // Defense-in-depth egress check on memory sensitivity.
            if (!MemoryPolicyDecisions.CanEgressEmbeddingWrite(mem.Status, mem.SensitivityLevel, embeddingProvider.MaxSensitivity))
                continue;

            var sim = CosineSimilarity(queryVector, vec.Vector);
            if (sim > 0.15)
                scores[mem.MemoryId] = RoundDeterministic(sim);
        }

        return (scores, scores.Count > 0, false);
    }

    private static IReadOnlyList<ScoredMemoryHit> FuseWithRrf(
        MemoryPartition actorPartition,
        IReadOnlyList<MemoryRecord> eligible,
        IReadOnlyList<ScoredMemoryHit> lexicalRanked,
        Dictionary<string, double> vectorScores,
        DateTimeOffset nowUtc,
        int topK)
    {
        var lexicalRankMap = new Dictionary<string, (int Rank, double Score)>(StringComparer.Ordinal);
        for (var i = 0; i < lexicalRanked.Count; i++)
            lexicalRankMap[lexicalRanked[i].Record.MemoryId] = (i + 1, lexicalRanked[i].LexicalScore);

        var eligibleById = eligible.ToDictionary(m => m.MemoryId, StringComparer.Ordinal);
        var vectorOrdered = vectorScores
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => eligibleById[kv.Key].UpdatedAtUtc)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToArray();

        var vectorRankMap = new Dictionary<string, (int Rank, double Score)>(StringComparer.Ordinal);
        for (var i = 0; i < vectorOrdered.Length; i++)
            vectorRankMap[vectorOrdered[i].Key] = (i + 1, vectorOrdered[i].Value);

        var candidateIds = new HashSet<string>(lexicalRankMap.Keys, StringComparer.Ordinal);
        foreach (var id in vectorRankMap.Keys)
            candidateIds.Add(id);

        var fused = new List<ScoredMemoryHit>(candidateIds.Count);
        foreach (var id in candidateIds)
        {
            var mem = eligibleById[id];
            var rrf = 0.0;
            var lexScore = 0.0;
            double? vecScore = null;

            if (lexicalRankMap.TryGetValue(id, out var lex))
            {
                rrf += 1.0 / (RrfConstantK + lex.Rank);
                lexScore = lex.Score;
            }

            if (vectorRankMap.TryGetValue(id, out var vec))
            {
                rrf += 1.0 / (RrfConstantK + vec.Rank);
                vecScore = vec.Score;
            }

            var decay = ComputeCategoryDecay(mem.Category, mem.UpdatedAtUtc, nowUtc);
            var boost = ComputeScopeBoost(actorPartition, mem);
            fused.Add(new ScoredMemoryHit(mem, RoundDeterministic(rrf * decay * boost), lexScore, vecScore));
        }

        fused.Sort(CompareHitsDeterministically);
        return fused.Take(topK).ToArray();
    }

    private void RecordVectorFailure(DateTimeOffset nowUtc)
    {
        lock (breakerLock)
        {
            consecutiveVectorFailures++;
            if (consecutiveVectorFailures >= circuitBreakerFailureThreshold)
                vectorCircuitOpenUntilUtc = nowUtc + circuitBreakerCooldown;
        }
    }

    private void ResetVectorCircuit()
    {
        lock (breakerLock)
        {
            consecutiveVectorFailures = 0;
            vectorCircuitOpenUntilUtc = null;
        }
    }

    private static double RoundDeterministic(double value) => Math.Round(value, 9, MidpointRounding.AwayFromZero);

    private static int CompareHitsDeterministically(ScoredMemoryHit a, ScoredMemoryHit b)
    {
        var scoreCmp = b.Score.CompareTo(a.Score);
        if (scoreCmp != 0) return scoreCmp;

        var updatedCmp = b.Record.UpdatedAtUtc.CompareTo(a.Record.UpdatedAtUtc);
        if (updatedCmp != 0) return updatedCmp;

        return string.Compare(a.Record.MemoryId, b.Record.MemoryId, StringComparison.Ordinal);
    }
}
