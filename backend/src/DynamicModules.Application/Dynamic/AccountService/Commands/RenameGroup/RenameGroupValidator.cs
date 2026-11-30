using DynamicModules.Domain.Entities.Dynamic;
using FluentValidation;

namespace DynamicModules.Application.Dynamic.AccountService.Commands.RenameGroup;

public class RenameGroupValidator : AbstractValidator<RenameGroupRequest>
{
    public RenameGroupValidator()
    {
        // 語系不在這裡檢查：由 handler 的 RequestLocale.ForWrite 決定（啟用語系要查政策快取）
        RuleFor(x => x.Name).NotEmpty().WithMessage("請輸入群組名稱").MaximumLength(PermissionGroup.NameMax).WithMessage($"群組名稱最多 {PermissionGroup.NameMax} 字");
    }
}
