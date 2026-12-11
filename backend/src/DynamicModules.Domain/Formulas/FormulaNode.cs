namespace DynamicModules.Domain.Formulas;

/// <summary>
/// 公式值型別。DateTime、Text、Schedule 只是中間值（HRM 設計 §6.3）：DateTime 給日曆函數與分鐘差用，
/// Text 只能出現在 IF 條件的等於／不等於比較，Schedule 是指向班別的參照欄位、只能當日曆函數的班別參數；三者都不能當公式欄位的結果。
/// </summary>
public enum FormulaValueType { Number, Date, Boolean, DateTime, Text, Schedule }

/// <summary>公式 AST。比較只會出現在 <see cref="IfNode"/> 的條件。</summary>
public abstract record FormulaNode;

public sealed record NumberNode(decimal Value) : FormulaNode;
public sealed record TextNode(string Value) : FormulaNode;
public sealed record FieldRefNode(long FieldId) : FormulaNode;
/// <summary>明細公式引用的表頭欄位（<c>{$parent.id}</c>，s3c K-03）；值取自 <see cref="FormulaEnv.Parent"/>。</summary>
public sealed record ParentRefNode(long FieldId) : FormulaNode;
public sealed record NegateNode(FormulaNode Operand) : FormulaNode;
public sealed record BinaryNode(char Op, FormulaNode Left, FormulaNode Right) : FormulaNode;
public sealed record CompareNode(string Op, FormulaNode Left, FormulaNode Right) : FormulaNode;
public enum RoundMode { Nearest, Up, Down }
/// <summary>取位：Digits 是常數或整數欄位（tx1a §8.4），執行時夾在 0～6；Up／Down 是遠離零、趨近零。</summary>
public sealed record RoundNode(FormulaNode Value, FormulaNode Digits, RoundMode Mode = RoundMode.Nearest) : FormulaNode;
public sealed record IfNode(FormulaNode Condition, FormulaNode Then, FormulaNode Else) : FormulaNode;
public sealed record DateDiffNode(FormulaNode Left, FormulaNode Right) : FormulaNode;
public sealed record DateAddNode(FormulaNode Date, FormulaNode Days) : FormulaNode;
public sealed record TodayNode : FormulaNode;
/// <summary>日曆與日期函數（HRM 設計 §6.3）；Name 是大寫函數名，參數型別已由 parser 檢查。</summary>
public sealed record CallNode(string Name, IReadOnlyList<FormulaNode> Args) : FormulaNode;
