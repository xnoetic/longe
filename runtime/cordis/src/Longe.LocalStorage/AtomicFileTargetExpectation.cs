namespace Longe.LocalStorage;

/// <summary>
/// 原子发布对 target 的显式前置期望；期望从调用方验证时刻一直约束到最终 publication
/// 线性化点，helper 不得在内部重新观察后自行推断 create/replace 而遗失原始前置条件。
/// </summary>
public abstract class AtomicFileTargetExpectation
{
    private AtomicFileTargetExpectation()
    {
    }

    /// <summary>不做前置期望；target 当前状态由发布流程自行观察并保持既有 create-or-replace 语义。</summary>
    public static AtomicFileTargetExpectation Any { get; } = new AnyExpectation();

    /// <summary>要求 target 在发布线性化点之前一直缺失；竞态 winner 必须原样保留。</summary>
    public static AtomicFileTargetExpectation Missing { get; } = new MissingExpectation();

    /// <summary>要求 target 保持为调用方已验证的 exact entry，并在发布前保持调用方定义的新鲜度。</summary>
    /// <param name="identity">由 <see cref="OwnerOnlyPath.CaptureFile(string, bool)"/> 捕获的 target identity。</param>
    /// <param name="freshness">
    /// 可选的调用方新鲜度复核；参数是当前承载已验证 entry 的路径，返回
    /// <see langword="false"/> 表示期望已失效。发布后复核时该路径可能是 displaced staging 路径。
    /// </param>
    public static AtomicFileTargetExpectation Existing(
        LocalPathIdentity identity,
        Func<string, bool>? freshness = null)
        => new ExistingExpectation(identity, freshness);

    /// <summary>无前置期望。</summary>
    public sealed class AnyExpectation : AtomicFileTargetExpectation
    {
        internal AnyExpectation()
        {
        }
    }

    /// <summary>target 必须缺失的期望。</summary>
    public sealed class MissingExpectation : AtomicFileTargetExpectation
    {
        internal MissingExpectation()
        {
        }
    }

    /// <summary>target 必须保持为已验证 entry 的期望。</summary>
    public sealed class ExistingExpectation : AtomicFileTargetExpectation
    {
        internal ExistingExpectation(LocalPathIdentity identity, Func<string, bool>? freshness)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (identity.Kind != LocalEntryKind.RegularFile)
            {
                throw new ArgumentException(
                    "guarded atomic target identity must be a regular file",
                    nameof(identity));
            }

            Identity = identity;
            Freshness = freshness;
        }

        internal LocalPathIdentity Identity { get; }

        internal Func<string, bool>? Freshness { get; }
    }
}
