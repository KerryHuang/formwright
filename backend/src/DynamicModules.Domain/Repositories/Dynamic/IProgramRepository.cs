using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IProgramRepository
{
    /// <summary>DYN 開頭最大代碼加一；尚無時從 DYN00001 起（DYN00000 保留給設計器）。</summary>
    Task<string> NextModuleProgramCodeAsync(CancellationToken ct);
    /// <summary>追蹤中的實體，給要改它的人用；判斷權限用 <see cref="IsActiveAsync"/>。</summary>
    Task<DynamicProgram?> GetAsync(string programCode, CancellationToken ct);
    /// <summary>存在且啟用；讀資料庫現在的值，不看這個 scope 追蹤中的實體（#638）。</summary>
    Task<bool> IsActiveAsync(string programCode, CancellationToken ct);
    void Add(DynamicProgram p);
}
