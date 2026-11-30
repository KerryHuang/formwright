using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;
using DynamicModules.Application.Dynamic.OrganizationService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Application.Dynamic.ViewService.Commands.UpdateView;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Policies;

/// <summary>#164 第 1 項：必填語系檢查的每個呼叫端，英文介面都回英文訊息（<c>{主詞} must include English</c>）。</summary>
public class RequiredTextLocalizedTests : DesignerTestBase
{
    private static readonly I18nText Zh = Text("只有繁中");

    public static TheoryData<string> Cases => new()
    {
        "module.create", "module.update", "module.update.blank", "department",
        "field.add", "field.update", "field.update.blank", "block.add", "block.update", "block.update.blank",
        "option.add", "option.update", "option.update.blank", "view.create", "view.update", "view.update.blank",
        "event", "conversion", "check.name", "check.message", "taskRule.name", "taskRule.title",
        "rule.validation", "rule.required", "approval.name",
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task MissingLocale_EnglishMessage(string name)
    {
        await NewModule("memo", activate: true);
        var text = await MustAdd("memo", FieldType.Text, label: "備註");
        var choice = await MustAdd("memo", FieldType.Enum, label: "類別");
        var option = (OptionResponse)(await Send(new AddOptionRequest(choice.Id, Text("甲"), null))).Data!;
        var detail = await Detail("memo");
        var block = detail.Blocks[0];
        var view = (ViewResponse)(await Send(new CreateViewRequest("memo", Text("清單"), false, [text.Id], null, [], false))).Data!;
        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.LocaleRequiredText.Code, JsonSerializer.SerializeToElement(new[] { "zh-TW", "en-US" }))))
            .IsSuccess.Should().BeTrue();
        var blank = new I18nText([]);
        var ct = CancellationToken.None;

        var (key, subject, result) = name switch
        {
            "module.create" => ("Name", "Name", await Send(new CreateModuleRequest("other", Zh, null, null, ModuleKind.Standalone, null))),
            "module.update" => ("Name", "Name", await Send(new UpdateModuleRequest("memo", Zh, null, null, detail.TitleFieldId))),
            "module.update.blank" => ("Name", "Name", await Send(new UpdateModuleRequest("memo", blank, null, null, detail.TitleFieldId))),
            "department" => ("name", "Name", await Send(new CreateDepartmentRequest(new DepartmentInput("d1", Zh, null, null, 0, true)))),
            "field.add" => ("Label", "Name", await Send(new AddFieldRequest("memo", block.Id, FieldType.Text, Zh, new FieldConfig()))),
            "field.update" => ("Label", "Name", await Send(new UpdateFieldRequest(text.Id, text.Type, Zh, new FieldConfig(), text.BlockId))),
            "field.update.blank" => ("Label", "Name", await Send(new UpdateFieldRequest(text.Id, text.Type, blank, new FieldConfig(), text.BlockId))),
            "block.add" => ("Label", "Name", await Send(new AddBlockRequest("memo", Zh))),
            "block.update" => ("Label", "Name", await Send(new UpdateBlockRequest(block.Id, Zh, false))),
            "block.update.blank" => ("Label", "Name", await Send(new UpdateBlockRequest(block.Id, blank, false))),
            "option.add" => ("Label", "Name", await Send(new AddOptionRequest(choice.Id, Zh, null))),
            "option.update" => ("Label", "Name", await Send(new UpdateOptionRequest(option.Id, Zh, null, true))),
            "option.update.blank" => ("Label", "Name", await Send(new UpdateOptionRequest(option.Id, blank, null, true))),
            "view.create" => ("Name", "Name", await Send(new CreateViewRequest("memo", Zh, false, [text.Id], null, [], false))),
            "view.update" => ("Name", "Name", await Send(new UpdateViewRequest(view.Id, Zh, [text.Id], null, [], false))),
            "view.update.blank" => ("Name", "Name", await Send(new UpdateViewRequest(view.Id, blank, [text.Id], null, [], false))),
            "event" => ("name", "Name", (await Svc<EventValidator>().ValidateAsync(
                new EventInput("e1", Zh, "none", true, new EventDefinition()), ct))!),
            "conversion" => ("name", "Name", (await Svc<ConversionValidator>().ValidateAsync(
                new ConversionInput("c1", Zh, "none", "none", true, new ConversionDefinition()), ct))!),
            "check.name" => ("name", "Name", (await Svc<CheckValidator>().ValidateAsync(Check(Zh, Text("訊息")), ct))!),
            "check.message" => ("definition.message", "Message", (await Svc<CheckValidator>().ValidateAsync(Check(Zh, Zh), ct))!),
            "taskRule.name" => ("name", "Name", await TaskRule(Zh, Text("標題"))),
            "taskRule.title" => ("tasks[0].title", "Title is required", await TaskRule(new I18nText(new Dictionary<string, string> { ["zh-TW"] = "名", ["en-US"] = "n" }), Zh)),
            "rule.validation" => ("rules[0].message", "A validation rule must have a message", await Send(new SaveRulesRequest("memo",
                [new RuleInput(RuleKind.Validation, J("{\"all\":[]}"), [$"field:{text.Id}"], null, Zh, true)]))),
            "rule.required" => ("rules[0].message", "Message", await Send(new SaveRulesRequest("memo",
                [new RuleInput(RuleKind.Required, J("{\"all\":[]}"), [$"field:{text.Id}"], null, Zh, true)]))),
            "approval.name" => ("name", "Name", await ApprovalName()),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

        result.IsInvalid.Should().BeTrue(result.Message);
        result.ErrorsIn("en-US").Should().ContainKey(key);
        var message = result.ErrorsIn("en-US")[key][0];
        // 這兩句沿用原本的固定訊息（不帶語系名稱），只驗它翻成英文
        if (name is "rule.validation" or "taskRule.title") message.Should().Be(subject);
        else message.Should().StartWith(subject).And.Contain("must include").And.Contain("English");
        message.Should().NotMatchRegex(@"\p{IsCJKUnifiedIdeographs}");
    }

    private static CheckInput Check(I18nText name, I18nText message) =>
        new("k1", name, "memo", true, new CheckDefinition([], "count", null, null, new CheckAssert("lte", new CheckLimit(1, null, null)), message));

    private async Task<ServiceResult> TaskRule(I18nText name, I18nText title)
    {
        var module = (await Svc<IModuleRepository>().GetByKeyAsync("memo", includeChildren: true, CancellationToken.None))!;
        var input = new TaskRuleInput("t1", name, true, TaskRuleRepeat.Once, new TaskRuleTriggerInput("manual", null, null), null,
            [new TaskRuleTaskInput("a", title, null, 0, null, 0, null)]);
        return (await Svc<TaskRuleValidator>().ValidateAsync(module, input, null, CancellationToken.None))!;
    }

    private async Task<ServiceResult> ApprovalName()
    {
        var module = (await Svc<IModuleRepository>().GetByKeyAsync("memo", includeChildren: true, CancellationToken.None))!;
        module.Workflow = new Workflow { InitialOptionId = 1 };
        return (await Svc<ApprovalFlowEditor>().ValidateRowAsync(module,
            new ApprovalFlowInput("f1", Zh, 2, 0, true, null!), null, CancellationToken.None))!;
    }
}
