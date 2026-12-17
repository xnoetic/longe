namespace Longe.Llm;

/// <summary>
/// 冻结 route/model 的输入能力查询。Host 在读取任何 attachment 对象或发起网络请求
/// 之前，用它做 capability fence；未知能力时返回 <c>null</c>（调用方 fail closed）。
/// </summary>
public interface ILlmInputCapabilities
{
    /// <summary>查询一个 provider route 与 model 是否接受图片输入。</summary>
    /// <param name="provider">冻结的 provider（route）名。</param>
    /// <param name="model">冻结的 model id。</param>
    /// <returns>接受为 <c>true</c>，明确拒绝为 <c>false</c>，未知为 <c>null</c>。</returns>
    bool? AdmitsImages(string provider, string model);
}
