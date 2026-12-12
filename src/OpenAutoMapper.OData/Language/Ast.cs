using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Language;

// The parsed request: a typed expression tree over view-model members plus the query plan (select mask, ordering,
// paging, $apply, $expand). Provider-neutral; the null rules are applied later (NullSemantics).

/// <summary>A relation an expression can name members of: an entity type, an aggregated output, or a lambda variable.</summary>
internal sealed class Scope
{
    public Scope(ODataEntityType? entity, ODataMember[] members, string? lambdaVariable = null, ODataNavigation? navigation = null)
    {
        Entity = entity;
        Members = members;
        LambdaVariable = lambdaVariable;
        Navigation = navigation;
    }

    /// <summary>The view model, or null for the output of $apply.</summary>
    public ODataEntityType? Entity { get; }

    public ODataMember[] Members { get; }

    public string? LambdaVariable { get; }

    /// <summary>For a lambda variable of any/all: the navigation whose child source the variable ranges over.</summary>
    public ODataNavigation? Navigation { get; }

    public static Scope Of(ODataEntityType entity) => new(entity, entity.Members);

    public ODataMember? Find(ReadOnlySpan<char> name)
    {
        if (Entity is not null)
        {
            return Entity.FindMember(name);
        }

        foreach (var m in Members)
        {
            if (name.SequenceEqual(m.Name))
            {
                return m;
            }
        }

        return null;
    }
}

internal enum CmpOp
{
    Eq,
    Ne,
    Gt,
    Ge,
    Lt,
    Le,
}

internal enum LikeKind
{
    Contains,
    StartsWith,
    EndsWith,
}

internal enum ArithOp
{
    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Negate,

    /// <summary>Bitwise and, for <c>has</c> on a flags enum stored as a number.</summary>
    BitAnd,
}

/// <summary>The static type of an expression. <see cref="IsPredicate"/> marks boolean conditions (comparisons, and/or…);
/// a Boolean member or literal is a value of kind <see cref="ValueKind.Boolean"/>.</summary>
internal readonly record struct ExprType(bool IsPredicate, ValueKind Kind, ODataEnumType? Enum, bool IsNull, bool Nullable)
{
    public static readonly ExprType Predicate = new(true, ValueKind.Boolean, null, false, false);

    public static readonly ExprType Null = new(false, ValueKind.String, null, true, true);

    public bool IsValue => !IsPredicate && !IsNull;

    public bool IsNumeric => IsValue && Enum is null && Kinds.IsNumeric(Kind);

    public bool IsIntegral => IsValue && Enum is null && ValueKinds.IsIntegral(Kind);

    public bool IsString => IsValue && Enum is null && Kind == ValueKind.String;

    public string Describe() => IsNull ? "null" : IsPredicate ? "a boolean expression" : Enum?.FullName ?? EdmTypes.Of(Kind);
}

internal static class Kinds
{
    public static bool IsNumeric(ValueKind kind) => ValueKinds.IsIntegral(kind) || kind is ValueKind.Single or ValueKind.Double or ValueKind.Decimal;

    /// <summary>The kind both numeric operands are promoted to (OData: integers widen; any decimal makes decimal; any
    /// floating point makes double, or single when both are single).</summary>
    public static ValueKind Promote(ValueKind a, ValueKind b)
    {
        if (a == b)
        {
            return a;
        }

        if (a is ValueKind.Double or ValueKind.Single || b is ValueKind.Double or ValueKind.Single)
        {
            return ValueKind.Double;
        }

        if (a == ValueKind.Decimal || b == ValueKind.Decimal)
        {
            return ValueKind.Decimal;
        }

        return Rank(a) >= Rank(b) ? a : b;
    }

    private static int Rank(ValueKind kind) => kind switch
    {
        ValueKind.Byte => 1,
        ValueKind.Int16 => 2,
        ValueKind.Int32 => 3,
        _ => 4,
    };
}

internal abstract class Expr
{
    public abstract ExprType Type { get; }
}

internal sealed class MemberExpr(Scope scope, ODataMember member) : Expr
{
    public Scope Scope { get; } = scope;

    public ODataMember Member { get; } = member;

    public override ExprType Type => new(false, Member.Kind, Member.Enum, false, Member.Nullable);
}

/// <summary>A literal; <see cref="Value"/> is null for the null literal. An enum literal holds the member's numeric
/// value (in the enum's underlying kind) and its type; the composer writes the name or the number, as the column stores it.</summary>
internal sealed class LiteralExpr(SqlValue? value, ODataEnumType? enumType = null) : Expr
{
    public SqlValue? Value { get; } = value;

    public ODataEnumType? EnumType { get; } = enumType;

    /// <summary>For <c>cast(null, T)</c>: the null's type, which a comparison checks.</summary>
    public ValueKind? NullOf { get; init; }

    /// <summary>
    /// For a DateTimeOffset literal converted to a time zone's wall-clock time (compared with a DateTime member): the
    /// instant it was, for a column that holds instants rather than wall-clock time.
    /// </summary>
    public DateTimeOffset? Instant { get; init; }

    public bool IsNull => Value is null;

    public override ExprType Type => Value is { } v ? new(false, v.Kind, EnumType, false, false) : ExprType.Null;
}

/// <summary>A predicate that is constantly true or false.</summary>
internal sealed class BoolLiteral(bool value) : Expr
{
    public bool Value { get; } = value;

    public override ExprType Type => ExprType.Predicate;
}

/// <summary>A canonical function returning a value: null in, null out.</summary>
internal sealed class FuncExpr(ScalarFunction function, Expr[] arguments, ExprType type) : Expr
{
    public ScalarFunction Function { get; } = function;

    public Expr[] Arguments { get; } = arguments;

    public override ExprType Type { get; } = type;
}

/// <summary>add sub mul div mod, unary minus (<see cref="Right"/> null), and the bitwise and of <c>has</c>.</summary>
internal sealed class ArithExpr(ArithOp op, Expr left, Expr? right, ExprType type) : Expr
{
    public ArithOp Op { get; } = op;

    public Expr Left { get; } = left;

    public Expr? Right { get; } = right;

    public override ExprType Type { get; } = type;
}

internal sealed class CompareExpr(Expr left, CmpOp op, Expr right) : Expr
{
    public Expr Left { get; } = left;

    public CmpOp Op { get; } = op;

    public Expr Right { get; } = right;

    public override ExprType Type => ExprType.Predicate;
}

internal sealed class InExpr(Expr target, LiteralExpr[] items) : Expr
{
    public Expr Target { get; } = target;

    public LiteralExpr[] Items { get; } = items;

    public override ExprType Type => ExprType.Predicate;
}

/// <summary>contains/startswith/endswith(target, 'literal').</summary>
internal sealed class LikeExpr(LikeKind kind, Expr target, LiteralExpr pattern) : Expr
{
    public LikeKind Kind { get; } = kind;

    public Expr Target { get; } = target;

    public LiteralExpr Pattern { get; } = pattern;

    public override ExprType Type => ExprType.Predicate;
}

/// <summary><c>Tags has Ns.Flags'A,B'</c>: null when the target is null (unlike eq/ne).</summary>
internal sealed class HasExpr(Expr target, LiteralExpr flags) : Expr
{
    public Expr Target { get; } = target;

    public LiteralExpr Flags { get; } = flags;

    public override ExprType Type => ExprType.Predicate;
}

internal sealed class LogicalExpr(bool isOr, Expr left, Expr right) : Expr
{
    public bool IsOr { get; } = isOr;

    public Expr Left { get; } = left;

    public Expr Right { get; } = right;

    public override ExprType Type => ExprType.Predicate;
}

internal sealed class NotExpr(Expr inner) : Expr
{
    public Expr Inner { get; } = inner;

    public override ExprType Type => ExprType.Predicate;
}

/// <summary><c>Lines/any(l: …)</c> or <c>Lines/all(l: …)</c>; <see cref="Predicate"/> is null for <c>any()</c>.</summary>
internal sealed class AnyAllExpr(bool isAll, Scope outer, ODataNavigation navigation, Scope lambda, Expr? predicate) : Expr
{
    public bool IsAll { get; } = isAll;

    public Scope Outer { get; } = outer;

    public ODataNavigation Navigation { get; } = navigation;

    public Scope Lambda { get; } = lambda;

    public Expr? Predicate { get; } = predicate;

    public override ExprType Type => ExprType.Predicate;
}

/// <summary>The null predicate: neither true nor false (so <c>not</c> of it is null too).</summary>
internal sealed class NullBoolLiteral : Expr
{
    public override ExprType Type => ExprType.Predicate;
}

/// <summary>A Boolean value used as a condition: null when the value is null.</summary>
internal sealed class IsTrueExpr(Expr value) : Expr
{
    public Expr Value { get; } = value;

    public override ExprType Type => ExprType.Predicate;
}

internal readonly record struct OrderKey(ODataMember Member, bool Descending);

internal sealed record AggregateSpec(AggregateKind Kind, ODataMember? Source, ODataMember Output);

/// <summary>$apply: filter(...) transformations, then groupby((…),aggregate(…)) or aggregate(…).</summary>
internal sealed record ApplySpec(Expr? PreFilter, ODataMember[] GroupBy, AggregateSpec[] Aggregates, Scope Output);

/// <summary>The options a request and each of its <c>$expand</c> items take: <c>$select $filter $orderby $top $skip $count $expand</c>.</summary>
internal class QueryOptions
{
    public required ODataMember[] Select { get; init; }

    public bool SelectExplicit { get; init; }

    public Expr? Filter { get; init; }

    public required OrderKey[] OrderBy { get; init; }

    /// <summary>Null when not given; always set on an expansion (<see cref="ODataLimits.MaxTop"/> by default).</summary>
    public int? Top { get; init; }

    public int Skip { get; init; }

    public bool Count { get; init; }

    public required ExpandSpec[] Expand { get; init; }
}

internal sealed class ExpandSpec : QueryOptions
{
    public required ODataNavigation Navigation { get; init; }

    public required Scope Scope { get; init; }

    /// <summary>The nested page's size.</summary>
    public int Take => Top.GetValueOrDefault();
}

internal enum ODataRequestKind
{
    Collection,
    Count,
    Entity,
}

/// <summary>The query plan of one request.</summary>
internal sealed class ODataQueryPlan : QueryOptions
{
    public required ODataEntityType EntityType { get; init; }

    public required Scope Root { get; init; }

    public required ODataRequestKind Kind { get; init; }

    public ApplySpec? Apply { get; init; }

    /// <summary>The relation $filter/$orderby/$select see: the root, or the $apply output.</summary>
    public Scope Output => Apply?.Output ?? Root;

    /// <summary>Key value of a lookup by key (<see cref="ODataRequestKind.Entity"/>).</summary>
    public SqlValue? Key { get; init; }

    /// <summary>The limits the request was parsed under; composition and execution apply the rest of them.</summary>
    public required ODataLimits Limits { get; init; }

    /// <summary>The zone of DateTime members (null: UTC, as 1.3.1): literals were converted with it, rows are written with it.</summary>
    public ODataTimeZone? DateTimeZone { get; init; }

    /// <summary>Whether a filter has any/all, which reads the entity set the service maps for the navigation's target.</summary>
    public bool UsesNavigations { get; init; }

    /// <summary>The same request with other paging: <c>$top</c>, <c>$skip</c> and <c>$count</c> as given.</summary>
    public ODataQueryPlan WithPaging(int? top, int skip, bool count) => new()
    {
        EntityType = EntityType,
        Root = Root,
        Kind = Kind,
        Apply = Apply,
        Select = Select,
        SelectExplicit = SelectExplicit,
        Filter = Filter,
        OrderBy = OrderBy,
        Top = top,
        Skip = skip,
        Count = count,
        Expand = Expand,
        Key = Key,
        Limits = Limits,
        DateTimeZone = DateTimeZone,
        UsesNavigations = UsesNavigations,
    };
}
