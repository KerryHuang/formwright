using System.Text;

namespace DynamicModules.Application.Common;

/// <summary>
/// 信件內文一律用 \n 換行。StringBuilder.AppendLine 跟著作業系統走，Windows 安裝版寄出的信（與摘要信的長度預算）會和 Linux 不同。
/// </summary>
internal static class MailBody
{
    public const string NewLine = "\n";

    public static StringBuilder AppendLf(this StringBuilder sb, string? text = null) => sb.Append(text).Append(NewLine);
}
