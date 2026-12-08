namespace DynamicModules.Domain.Formulas;

public enum FormulaValueType { Number, Date, Boolean }

/// <summary>公式 AST。比較只會出現在 <see cref="IfNode"/> 的條件。</summary>
public abstract record FormulaNode;

public sealed record NumberNode(decimal Value) : FormulaNode;
public sealed record FieldRefNode(long FieldId) : FormulaNode;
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
