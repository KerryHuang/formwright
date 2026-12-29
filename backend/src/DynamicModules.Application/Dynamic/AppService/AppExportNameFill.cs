using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Localization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 套件格式要求每個名稱都有繁中（<see cref="AppPackageValidator"/>），必填語系不含繁中時建的名稱可能沒有：匯出時用退回鏈的值補成繁中、
/// 其他語系照留，並依種類各列一條警告（#128，使用者裁決 2026-11-26）。驗證規則訊息與有字的必填規則訊息格式上也要有繁中，同樣處理（#181）。
/// 只用在下載的套件與範本檔；升級比對的現況與主檔合併照資料庫原樣。
/// 其餘選填的文字（說明、其他種類的規則訊息、檢查訊息、連線標籤、通知內文）不補；整合與計畫宣告是匯入時驗過的原文，不改。
/// </summary>
public static class AppExportNameFill
{
    /// <summary>同一種類補了值的名稱；<see cref="Kind"/> 是訊息鍵去掉前綴（例如 Field），畫面的分類標籤用它查。</summary>
    public sealed record Group(string Kind, IReadOnlyList<string> Names);

    public sealed record Result(AppPackageData Package, List<string> Warnings, List<string> Errors, List<Group> Fills);

    public sealed record TemplateResult(TemplatePackage Package, List<string> Errors, List<Group> Fills);

    /// <summary>每一種補值警告的訊息鍵都以它開頭。</summary>
    public const string KindPrefix = "ExportNameFilled";

    public static Result Apply(AppPackageData p, LocaleContext locale, IMessageCatalog messages)
    {
        var filler = new Filler(locale, messages);

        AppPackageReport Report(AppPackageReport r) => r with
        {
            Name = filler.Fill(r.Name, MessageText.ExportNameFilledReport,
                overflow: () => messages.Get(locale, MessageText.ExportReportNameTooManyLocales, filler.Shown(r.Name), I18nNameRules.MaxLocales)),
            Definition = r.Definition with
            {
                Measures = r.Definition.Measures.Select(m => m.Label is not { } label ? m : m with
                {
                    Label = filler.Fill(label, MessageText.ExportNameFilledMeasure, filler.Shown(r.Name),
                        () => messages.Get(locale, MessageText.ExportMeasureLabelTooManyLocales, filler.Shown(r.Name), m.Id, I18nNameRules.MaxLocales))
                }).ToList()
            }
        };
        AppApprovalFlow Flow(AppApprovalFlow f) => f with
        {
            Name = filler.Fill(f.Name, MessageText.ExportNameFilledApprovalFlow),
            Stages = f.Stages?.Select(s => s with { Name = filler.Fill(s.Name, MessageText.ExportNameFilledApprovalNode, filler.Shown(f.Name)) }).ToList(),
            // 只有簽核與通知節點的名稱、通知標題是必填
            Nodes = f.Nodes?.Select(n => n.Kind is not (ApprovalNodeKinds.Approval or ApprovalNodeKinds.Notify) ? n : n with
            {
                Name = n.Name is { } name ? filler.Fill(name, MessageText.ExportNameFilledApprovalNode, filler.Shown(f.Name)) : null,
                Template = n.Template is { } t
                    ? t with { Title = filler.Fill(t.Title, MessageText.ExportNameFilledNotifyTitle, filler.Shown(f.Name)) }
                    : null
            }).ToList()
        };

        var package = p with
        {
            Manifest = p.Manifest with { Name = filler.Fill(p.Manifest.Name, MessageText.ExportNameFilledApp) },
            Groups = p.Groups.Select(g => g with { Name = filler.Fill(g.Name, MessageText.ExportNameFilledGroup) }).ToList(),
            Modules = p.Modules.Select(filler.Module).ToList(),
            Contributions = p.Contributions.Select(c => c with
            {
                Block = c.Block with { Name = filler.Fill(c.Block.Name, MessageText.ExportNameFilledBlock, $"{c.Master}/{c.Module}") },
                Fields = c.Fields.Select(f => filler.Field(f, $"{c.Master}/{c.Module}")).ToList()
            }).ToList(),
            Reports = p.Reports.Select(Report).ToList(),
            Conversions = p.Conversions.Select(c => c with { Name = filler.Fill(c.Name, MessageText.ExportNameFilledConversion) }).ToList(),
            PrintTemplates = p.PrintTemplates.Select(t => t with { Name = filler.Fill(t.Name, MessageText.ExportNameFilledPrintTemplate) }).ToList(),
            Events = p.Events.Select(e => e with { Name = filler.Fill(e.Name, MessageText.ExportNameFilledEvent) }).ToList(),
            Checks = p.Checks.Select(c => c with { Name = filler.Fill(c.Name, MessageText.ExportNameFilledCheck) }).ToList(),
            TaskRules = p.TaskRules.Select(r => r with
            {
                Name = filler.Fill(r.Name, MessageText.ExportNameFilledTaskRule),
                Tasks = r.Tasks.Select(t => t with { Title = filler.Fill(t.Title, MessageText.ExportNameFilledTaskTitle, filler.Shown(r.Name)) }).ToList()
            }).ToList(),
            ApprovalFlows = p.ApprovalFlows.Select(Flow).ToList()
        };
        var groups = filler.Filled();
        var warnings = groups
            .Select(g => messages.Get(locale, KindPrefix + g.Kind, string.Join(messages.Get(locale, MessageText.ListSeparator), g.Names)))
            .ToList();
        return new Result(package, warnings, filler.Errors, groups);
    }

    /// <summary>
    /// 下載的範本檔（#190）：和積木包同一套補值。範本名稱就是主模組的名稱，跟著補、不另列。
    /// </summary>
    public static TemplateResult ApplyTemplate(TemplatePackage p, LocaleContext locale, IMessageCatalog messages)
    {
        var filler = new Filler(locale, messages);
        var package = p with { Name = AppExporter.PackageName(p.Name), Modules = p.Modules.Select(filler.Module).ToList() };
        return new TemplateResult(package, filler.Errors, filler.Filled());
    }

    private sealed class Filler(LocaleContext locale, IMessageCatalog messages)
    {
        private readonly List<(string Kind, string Name)> _filled = [];

        public List<string> Errors { get; } = [];

        /// <summary>警告與錯誤裡顯示的名稱：請求語系的退回鏈只認內建語系，都沒有就取第一個有值的（和 <see cref="AppExporter.PackageName"/> 補值同一套）。</summary>
        public string Shown(I18nText name)
        {
            var compact = name.Compacted();
            var shown = compact.Resolve(locale);
            return shown.Length > 0 ? shown : compact.Values.Values.FirstOrDefault() ?? "";
        }

        public List<Group> Filled() => _filled.GroupBy(f => f.Kind, f => f.Name)
            .Select(g => new Group(g.Key[KindPrefix.Length..], g.Distinct().ToList()))
            .ToList();

        // path 是由外到內的上層名稱（模組 / 欄位 / 選項），讓警告指得出是哪一個
        public I18nText Fill(I18nText name, string kind, string? parent = null, Func<string>? overflow = null)
        {
            if (name is null) return name!;
            var compact = name.Compacted();
            if (compact.HasText(I18nText.FallbackLocale) || compact.Values.Count == 0) return name;
            var shown = parent is null ? Shown(compact) : $"{parent} / {Shown(compact)}";
            // 補上繁中會超過語系數上限、匯不回去：整份拒絕並指出是哪一個，不默默刪原有語系（kr3 複審 R3）
            if (compact.Values.Count >= I18nNameRules.MaxLocales)
            {
                Errors.Add(overflow?.Invoke() ?? messages.Get(locale, MessageText.ExportNameTooManyLocales, shown, I18nNameRules.MaxLocales));
                return name;
            }
            _filled.Add((kind, shown));
            return AppExporter.PackageName(compact);
        }

        private string Under(string? parent, I18nText name) => parent is null ? Shown(name) : $"{parent} / {Shown(name)}";

        public TemplateField Field(TemplateField f, string parent) => f with
        {
            Label = Fill(f.Label, MessageText.ExportNameFilledField, parent),
            Options = f.Options.Select(o => o with { Label = Fill(o.Label, MessageText.ExportNameFilledOption, Under(parent, f.Label)) }).ToList()
        };

        private TemplateRule Rule(TemplateRule r, string parent) =>
            r.Kind is not (RuleKind.Validation or RuleKind.Required) || r.Message is not { } message ? r : r with
            {
                Message = Fill(message, MessageText.ExportNameFilledRuleMessage, parent,
                    () => messages.Get(locale, MessageText.ExportRuleMessageTooManyLocales, $"{parent} / {Shown(message)}", I18nNameRules.MaxLocales))
            };

        public TemplateModule Module(TemplateModule m) => m with
        {
            Name = Fill(m.Name, MessageText.ExportNameFilledModule),
            Section = m.Section is { } s ? Fill(s, MessageText.ExportNameFilledSection, Shown(m.Name)) : null,
            Blocks = m.Blocks.Select(b => b with
            {
                Label = Fill(b.Label, MessageText.ExportNameFilledBlock, Shown(m.Name)),
                Fields = b.Fields.Select(f => Field(f, Shown(m.Name))).ToList()
            }).ToList(),
            Views = m.Views.Select(v => v with { Name = Fill(v.Name, MessageText.ExportNameFilledView, Shown(m.Name)) }).ToList(),
            Rules = m.Rules.Select(r => Rule(r, Shown(m.Name))).ToList()
        };
    }
}
