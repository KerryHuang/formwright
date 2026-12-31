using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Common.Visibility;

/// <summary>
/// 讀者看得到的一筆記錄（vg1 設計 §5.3）：只有 <see cref="IRecordGate"/> 的視圖能建，值與範圍判斷來自同一次查詢。
/// 刻意不提供原始記錄與 ValuesJson；看不到的欄位一律是「隱藏」，和空白分開。
/// </summary>
public sealed class VisibleRecord
{
    private readonly ModuleView _view;
    private readonly string _json;
    private IReadOnlyDictionary<string, JsonElement?>? _parsed;

    /// <summary>
    /// 原始記錄，只給還收 <see cref="Record"/> 的元件（參照標題 U4、到期標示與簽核 U5 等）與組回應的白名單用；
    /// 能用的檔案列在 <c>record-source-rows.txt</c>，只減不增。看不到的欄位都在裡面，不可以拿它的值直接給人看。
    /// </summary>
    internal Record SourceRow { get; }

    internal IModuleView View => _view;

    internal EffectivePermissions Perms => _view.Perms;

    /// <summary>同一次查詢讀到的值換一個視圖看（同模組、同資料範圍，只有欄位可見性不同，例：簽核可動作者的彙總放寬）；範圍不同就丟例外。</summary>
    internal VisibleRecord As(IModuleView view) => view is ModuleView other && other.Covers(_view)
        ? new VisibleRecord(other, SourceRow) : throw new InvalidOperationException("換視圖時模組與資料範圍要相同");

    internal VisibleRecord(ModuleView view, Record row)
    {
        (_view, SourceRow) = (view, row);
        (Id, ModuleId) = (row.Id, row.ModuleId);
        Title = view.TitleVisible ? row.Title : null;
        _json = row.ValuesJson;
    }

    public long Id { get; }
    public long ModuleId { get; }

    /// <summary>標題；決定標題的欄位有任何一個看不到時 null。</summary>
    public string? Title { get; }

    /// <summary>這筆（明細看根表頭）的流程狀態看得到；沒有流程為 false。</summary>
    public bool StatusVisible => _view.StatusVisible;

    /// <summary>只含看得到的啟用中欄位；交給既有的純函式前，要先確認依賴的欄位都看得到（這裡沒有的鍵分不出隱藏與空白）。</summary>
    public IReadOnlyDictionary<string, JsonElement?> VisibleValues => _parsed ??=
        RecordValueProcessor.Parse(_json).Where(kv => _view.VisibleKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

    public bool CanSee(Field field) => _view.CanSee(field);

    public FieldValue Get(Field field) => _view.CanSee(field) ? new FieldValue(VisibleValues.GetValueOrDefault(field.Key)) : default;

    /// <summary>
    /// 由這筆記錄推得的數字要放進訊息或回應時用（T-17）：<paramref name="dependsOn"/> 列出全部原料欄位，
    /// 空清單、別的模組的欄位、停用或看不到的欄位，任一成立就隱藏。
    /// </summary>
    public Disclosed Disclose(decimal value, params Field[] dependsOn) =>
        dependsOn.Length > 0 && dependsOn.All(_view.CanSee) ? new Disclosed(value) : default;
}

/// <summary>
/// 以 id 定位到的一筆表頭（<see cref="IRecordGate.LocateAsync"/>）：還沒判斷讀者看不看得到，所以只交出 id 與模組，
/// 值要經 <see cref="IModuleView.ReadAsync"/>。
/// </summary>
public sealed class LocatedRecord
{
    internal LocatedRecord(Module module, Record row) => (Module, SourceRow) = (module, row);

    public long Id => SourceRow.Id;
    public Module Module { get; }

    /// <summary>同 <see cref="VisibleRecord.SourceRow"/>，只用來判斷授權（簽核任務、範圍），不拿它的值回應。</summary>
    internal Record SourceRow { get; }
}

/// <summary>欄位值；<c>default</c> 是隱藏。</summary>
public readonly record struct FieldValue
{
    private readonly bool _visible;
    private readonly JsonElement? _value;

    internal FieldValue(JsonElement? value) => (_visible, _value) = (true, value);

    public bool IsHidden => !_visible;

    /// <summary>隱藏回 false；看得到但空白時回 true、值是 null。</summary>
    public bool TryGet(out JsonElement? value)
    {
        value = _value;
        return _visible;
    }
}

/// <summary>可能隱藏的數字；只能由 <see cref="VisibleRecord.Disclose"/> 建立，<c>default</c> 是隱藏。訊息工廠的參數用它，傳裸數字編不過。</summary>
public readonly record struct Disclosed
{
    /// <summary>遮蔽字元，和檢查訊息同一個。</summary>
    public const string Mask = "…";

    private readonly bool _visible;
    private readonly decimal _value;

    internal Disclosed(decimal value) => (_visible, _value) = (true, value);

    public bool IsHidden => !_visible;

    public bool TryGet(out decimal value)
    {
        value = _value;
        return _visible;
    }

    public string Text => _visible ? _value.ToString("0.############################", CultureInfo.InvariantCulture) : Mask;

    public override string ToString() => Text;
}
