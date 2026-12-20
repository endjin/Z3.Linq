namespace Z3.Linq;

using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

using MiaPlaza.ExpressionUtils;
using MiaPlaza.ExpressionUtils.Evaluating;

using Microsoft.Z3;

/// <summary>
/// Translates the LINQ expression tree of one theorem constraint into a Z3 expression.
/// </summary>
/// <remarks>
/// One instance translates one constraint: the Z3 context, the environment its symbols are bound
/// in, and the lambda's parameter are fixed for the whole walk, so they are held as fields and set
/// once by <see cref="Translate"/> rather than threaded through every method. Driven by
/// <c>Theorem</c> during <c>Solve</c> and <c>Optimize</c>, which build the <see cref="Environment"/>
/// it translates against.
/// </remarks>
internal sealed class ExpressionVisitor
{
    /// <summary>The generic definition of <see cref="Z3Methods.Distinct{T}"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo DistinctMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.Distinct))!;

    /// <summary>The definition of <see cref="Z3Methods.ExactlyOne"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo ExactlyOneMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.ExactlyOne))!;

    /// <summary>The definition of <see cref="Z3Methods.AtMostOne"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo AtMostOneMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.AtMostOne))!;

    /// <summary>The definition of <see cref="Z3Methods.AtLeastOne"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo AtLeastOneMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.AtLeastOne))!;

    /// <summary>The definition of <see cref="Z3Methods.WeightedAtLeast"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo WeightedAtLeastMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.WeightedAtLeast))!;

    /// <summary>The definition of <see cref="Z3Methods.WeightedAtMost"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo WeightedAtMostMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.WeightedAtMost))!;

    /// <summary>The definition of <see cref="Z3Methods.WeightedExactly"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo WeightedExactlyMethod = typeof(Z3Methods).GetMethod(nameof(Z3Methods.WeightedExactly))!;

    /// <summary>The generic definition of <see cref="Enumerable.ToArray{TSource}"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo EnumerableToArrayMethod =
        typeof(Enumerable).GetMethods().First(m => m.Name == nameof(Enumerable.ToArray));

    /// <summary>The generic definition of the two-argument <see cref="Enumerable.Select{TSource, TResult}(IEnumerable{TSource}, Func{TSource, TResult})"/>, cached for the call-site match.</summary>
    private static readonly MethodInfo EnumerableSelectMethod =
        typeof(Enumerable).GetMethods().First(m => m.Name == nameof(Enumerable.Select) && m.GetParameters().Length == 2);

    private readonly Context context;
    private readonly Environment environment;
    private readonly ParameterExpression param;

    private ExpressionVisitor(Context context, Environment environment, ParameterExpression param)
    {
        this.context = context;
        this.environment = environment;
        this.param = param;
    }

    /// <summary>
    /// Translates a constraint's expression tree into a Z3 expression handle.
    /// </summary>
    /// <param name="context">Z3 context.</param>
    /// <param name="environment">Environment with bindings of theorem variables to Z3 handles.</param>
    /// <param name="expression">LINQ expression tree to be translated.</param>
    /// <param name="param">The constraint lambda's parameter, i.e. the theorem's environment variable.</param>
    /// <returns>Z3 expression handle.</returns>
    internal static Expr Translate(Context context, Environment environment, Expression expression, ParameterExpression param)
    {
        return new ExpressionVisitor(context, environment, param).Visit(expression);
    }

    private Expr Visit(Expression expression)
    {
        // Largely table-driven mechanism, providing constructor lambdas to Visit* methods,
        // classified by node type and arity. The lambdas take the context so they stay
        // non-capturing and are cached by the compiler rather than allocated per node.
        switch (expression.NodeType)
        {
            case ExpressionType.And:
            case ExpressionType.AndAlso:
                return VisitBitwise((BinaryExpression)expression, "&", static (ctx, a, b) => ctx.MkAnd(a, b), static (ctx, a, b) => ctx.MkBVAND(a, b));

            case ExpressionType.Or:
            case ExpressionType.OrElse:
                return VisitBitwise((BinaryExpression)expression, "|", static (ctx, a, b) => ctx.MkOr(a, b), static (ctx, a, b) => ctx.MkBVOR(a, b));

            case ExpressionType.ExclusiveOr:
                return VisitBitwise((BinaryExpression)expression, "^", static (ctx, a, b) => ctx.MkXor(a, b), static (ctx, a, b) => ctx.MkBVXOR(a, b));

            // C# spells both boolean '!' and bitwise '~' with the Not node (OnesComplement is the
            // alternative spelling some providers emit for '~'); the operand's sort decides.
            case ExpressionType.Not:
            case ExpressionType.OnesComplement:
                return VisitUnary((UnaryExpression)expression, static (ctx, a) => a switch
                {
                    BoolExpr boolExpr => ctx.MkNot(boolExpr),
                    BitVecExpr bvExpr => ctx.MkBVNot(bvExpr),
                    _ => throw new NotSupportedException("The '~' operator is supported only on bit-vector (uint/ulong) symbols; '!' only on Boolean operands."),
                });

            case ExpressionType.Negate:
            case ExpressionType.NegateChecked:
                return VisitUnary((UnaryExpression)expression, static (ctx, a) => ctx.MkUnaryMinus((ArithExpr)a));

            case ExpressionType.Add:
            case ExpressionType.AddChecked:
                return VisitArithmetic((BinaryExpression)expression, static (ctx, a, b) => ctx.MkAdd(a, b), static (ctx, a, b) => ctx.MkBVAdd(a, b));

            case ExpressionType.Subtract:
            case ExpressionType.SubtractChecked:
                return VisitArithmetic((BinaryExpression)expression, static (ctx, a, b) => ctx.MkSub(a, b), static (ctx, a, b) => ctx.MkBVSub(a, b));

            case ExpressionType.Multiply:
            case ExpressionType.MultiplyChecked:
                return VisitArithmetic((BinaryExpression)expression, static (ctx, a, b) => ctx.MkMul(a, b), static (ctx, a, b) => ctx.MkBVMul(a, b));

            case ExpressionType.Divide:
                return VisitArithmetic((BinaryExpression)expression, static (ctx, a, b) => ctx.MkDiv(a, b), static (ctx, a, b) => ctx.MkBVUDiv(a, b));

            case ExpressionType.Modulo:
                return VisitBinary((BinaryExpression)expression, static (ctx, a, b) => (a, b) switch
                {
                    (BitVecExpr ba, BitVecExpr bb) => ctx.MkBVURem(ba, bb),
                    (IntExpr ia, IntExpr ib) => ctx.MkRem(ia, ib),
                    _ => throw new NotSupportedException("The modulo operator is supported only on integer or bit-vector operands; Z3 has no remainder on real-sorted values."),
                });

            case ExpressionType.LeftShift:
                return VisitShift((BinaryExpression)expression, "<<", static (ctx, a, b) => ctx.MkBVSHL(a, b));

            case ExpressionType.RightShift:
                return VisitShift((BinaryExpression)expression, ">>", static (ctx, a, b) => ctx.MkBVLSHR(a, b));

            case ExpressionType.LessThan:
                return VisitComparison((BinaryExpression)expression, static (ctx, a, b) => ctx.MkLt(a, b), static (ctx, a, b) => ctx.MkBVULT(a, b));

            case ExpressionType.LessThanOrEqual:
                return VisitComparison((BinaryExpression)expression, static (ctx, a, b) => ctx.MkLe(a, b), static (ctx, a, b) => ctx.MkBVULE(a, b));

            case ExpressionType.GreaterThan:
                return VisitComparison((BinaryExpression)expression, static (ctx, a, b) => ctx.MkGt(a, b), static (ctx, a, b) => ctx.MkBVUGT(a, b));

            case ExpressionType.GreaterThanOrEqual:
                return VisitComparison((BinaryExpression)expression, static (ctx, a, b) => ctx.MkGe(a, b), static (ctx, a, b) => ctx.MkBVUGE(a, b));

            case ExpressionType.Equal:
                return VisitBinary((BinaryExpression)expression, static (ctx, a, b) => ctx.MkEq(a, b));

            case ExpressionType.NotEqual:
                return VisitBinary((BinaryExpression)expression, static (ctx, a, b) => ctx.MkNot(ctx.MkEq(a, b)));

            case ExpressionType.MemberAccess:
                return VisitMember((MemberExpression)expression);

            case ExpressionType.Constant:
                return VisitConstantValue(((ConstantExpression)expression).Value!);

            case ExpressionType.Call:
                return VisitCall((MethodCallExpression)expression);

            case ExpressionType.Conditional:
                return VisitConditional((ConditionalExpression)expression);

            case ExpressionType.ArrayIndex:
                return VisitBinary((BinaryExpression)expression, static (ctx, a, b) => ctx.MkSelect((ArrayExpr)a, b));

            case ExpressionType.Index:
                return VisitIndex((IndexExpression)expression, static (ctx, a, b) => ctx.MkSelect((ArrayExpr)a, b));

            case ExpressionType.Convert:
                return VisitConvert((UnaryExpression)expression);

            case ExpressionType.Power:
                return VisitBinary((BinaryExpression)expression, static (ctx, a, b) => ctx.MkPower((ArithExpr)a, (ArithExpr)b));

            default:
                throw new NotSupportedException("Unsupported expression node type encountered: " + expression.NodeType);
        }
    }

    private Expr VisitConvert(UnaryExpression expression)
    {
        if (expression.Type == expression.Operand.Type)
        {
            return Visit(expression.Operand);
        }

        Expr inner = Visit(expression.Operand);

        // A numeric conversion the compiler inserted, or the caller wrote, means one of three
        // things in Z3, and which one depends on the sorts involved rather than on the CLR
        // types: nothing at all when both types map to the same sort (short to int, int to
        // long, float to double), except that a cast narrowing one integer type to another
        // wraps; integer-to-real when the operand is an integer and the target a real (int to
        // double, int to decimal); real-to-integer the other way round. The target sort comes
        // from the same mapping the symbols are declared with, so a conversion can never
        // disagree with a symbol about what a type is.
        //
        // This used to be a switch on the target type alone, which assumed the operand sort from
        // it - int-to-real for every conversion to double, real-to-int for every conversion to
        // int - and had no arm at all for long, float or decimal. See #63 and #76.
        Sort? targetSort = expression.Type == typeof(char)
            ? this.context.IntSort
            : Theorem.TryGetSymbolSort(this.context, Type.GetTypeCode(expression.Type));

        if (targetSort is not null)
        {
            // A conversion that calls an operator method runs C# the visitor cannot see into, so
            // translating it from the sorts alone would drop whatever the operator does. Decimal's
            // built-in conversions are operator methods on decimal too, and are the numeric
            // conversions translated here; any other operator is refused.
            if (expression.Method is { } method && method.DeclaringType != typeof(decimal))
            {
                throw new NotSupportedException(
                    $"The conversion '{expression}' calls the user-defined operator {method.DeclaringType}.{method.Name}, which cannot be translated: only built-in numeric conversions are supported.");
            }

            if (inner.Sort.Equals(targetSort))
            {
                return inner is IntExpr intInner
                    ? WrapIntoRange(intInner, expression.Operand.Type, expression.Type)
                    : inner;
            }

            if (inner.IsInt && targetSort is RealSort)
            {
                return this.context.MkInt2Real((IntExpr)inner);
            }

            if (inner.IsReal && targetSort is IntSort)
            {
                return TruncateTowardZero((RealExpr)inner);
            }

            // Between the two bit-vector widths, uint and ulong. Both are unsigned, so widening
            // zero-extends, and an explicit narrowing cast keeps the low bits, as an unchecked C#
            // cast does.
            if (inner is BitVecExpr bvInner && targetSort is BitVecSort bvTarget)
            {
                return bvTarget.Size > bvInner.SortSize
                    ? this.context.MkZeroExt(bvTarget.Size - bvInner.SortSize, bvInner)
                    : this.context.MkExtract(bvTarget.Size - 1, 0, bvInner);
            }
        }

        throw new NotImplementedException($"Cast '{expression.Operand} ({expression.Operand.Type})' to {expression.Type}");
    }

    /// <summary>
    /// Converts a real to an integer by truncating toward zero, as a C# conversion from
    /// <c>double</c>, <c>float</c> or <c>decimal</c> to an integer type does.
    /// </summary>
    /// <param name="value">The real-sorted operand.</param>
    /// <returns>The integer part of <paramref name="value"/>.</returns>
    /// <remarks>
    /// Z3's real-to-integer conversion is a floor, which agrees with C# only for a non-negative
    /// operand: the floor of -2.5 is -3, but <c>(int)-2.5</c> is -2. A negative operand is
    /// negated, floored and negated back, which is its ceiling.
    /// </remarks>
    private Expr TruncateTowardZero(RealExpr value)
    {
        RealExpr zero = this.context.MkReal(0);

        return this.context.MkITE(
            this.context.MkGe(value, zero),
            this.context.MkReal2Int(value),
            this.context.MkUnaryMinus(this.context.MkReal2Int((RealExpr)this.context.MkUnaryMinus(value))));
    }

    /// <summary>
    /// Wraps an integer-sorted value into the range of the conversion's target type, as an
    /// unchecked C# conversion between integer types does.
    /// </summary>
    /// <param name="value">The translated operand.</param>
    /// <param name="from">The operand's CLR type.</param>
    /// <param name="to">The conversion's target CLR type.</param>
    /// <returns><paramref name="value"/> unchanged for a widening conversion; otherwise the value
    /// wrapped into the target's range.</returns>
    /// <remarks>
    /// Every integer CLR type except <c>uint</c> and <c>ulong</c> is an unbounded integer in Z3,
    /// so a narrowing cast such as <c>(int)</c> of a <c>long</c> changes nothing about the sort,
    /// but C# keeps only the low bits: <c>(int)4294967295L</c> is -1. With a target range of
    /// size <c>n</c> starting at <c>low</c>, the wrapped value is
    /// <c>((value - low) mod n) + low</c>. Z3's <c>mod</c> by a positive constant is never
    /// negative, so this covers signed and unsigned targets and negative operands alike. A
    /// <c>checked</c> conversion is a different node type, which is not translated.
    /// </remarks>
    private Expr WrapIntoRange(IntExpr value, Type from, Type to)
    {
        // A long target holds every integer source, and its range has no size that fits in a long.
        if (IntegerRange(to) is not (long low, long high) || (low == long.MinValue && high == long.MaxValue))
        {
            return value;
        }

        if (IntegerRange(from) is (long fromLow, long fromHigh) && fromLow >= low && fromHigh <= high)
        {
            return value;
        }

        IntExpr size = this.context.MkInt(high - low + 1);

        if (low == 0)
        {
            return this.context.MkMod(value, size);
        }

        IntExpr lowExpr = this.context.MkInt(low);
        IntExpr shifted = (IntExpr)this.context.MkSub(value, lowExpr);

        return this.context.MkAdd(this.context.MkMod(shifted, size), lowExpr);
    }

    /// <summary>
    /// The range of an integer CLR type that travels through Z3 as an integer, or
    /// <see langword="null"/> for any other type.
    /// </summary>
    /// <param name="type">The CLR type; an enum gives its underlying type's range.</param>
    /// <returns>The inclusive range, or <see langword="null"/>.</returns>
    private static (long Low, long High)? IntegerRange(Type type)
    {
        return type == typeof(char)
            ? (char.MinValue, char.MaxValue)
            : Type.GetTypeCode(type) is TypeCode.DateTime ? null : Theorem.GetBounds(Type.GetTypeCode(type));
    }

    /// <summary>
    /// Translates a binary expression, combining the translated operands with <paramref name="ctor"/>.
    /// </summary>
    /// <param name="expression">Binary expression.</param>
    /// <param name="ctor">Combines the context and the two recursively translated operands.</param>
    /// <returns>Z3 expression handle.</returns>
    private Expr VisitBinary(BinaryExpression expression, Func<Context, Expr, Expr, Expr> ctor)
    {
        return ctor(this.context, Visit(expression.Left), Visit(expression.Right));
    }

    /// <summary>
    /// Translates an arithmetic operator, choosing the integer/real form or the bit-vector form
    /// from the operands' sort.
    /// </summary>
    /// <param name="expression">Binary expression.</param>
    /// <param name="arith">Builds the term for integer- or real-sorted operands.</param>
    /// <param name="bv">Builds the term for bit-vector operands.</param>
    /// <returns>Z3 expression handle.</returns>
    /// <remarks>
    /// A bit-vector symbol (an unsigned CLR type) carries wrapping arithmetic; an <c>int</c>,
    /// <c>long</c> or real symbol carries mathematical arithmetic. Both operands share a sort,
    /// since C# would not compile a mixed expression without a conversion, which
    /// <see cref="VisitConvert"/> handles first.
    /// <para>
    /// A <c>checked</c> operator on bit-vectors is refused. The bit-vector form wraps, so a
    /// translation would return a wrapped model for a predicate that C# evaluates by throwing
    /// <see cref="OverflowException"/>, which is a solution the caller could not have got by
    /// running the predicate.
    /// </para>
    /// </remarks>
    private Expr VisitArithmetic(BinaryExpression expression, Func<Context, ArithExpr, ArithExpr, ArithExpr> arith, Func<Context, BitVecExpr, BitVecExpr, BitVecExpr> bv)
    {
        Expr left = Visit(expression.Left);
        Expr right = Visit(expression.Right);

        if (left is not BitVecExpr bvLeft)
        {
            return arith(this.context, (ArithExpr)left, (ArithExpr)right);
        }

        if (expression.NodeType is ExpressionType.AddChecked or ExpressionType.SubtractChecked or ExpressionType.MultiplyChecked)
        {
            throw new NotSupportedException(
                $"A checked '{expression.NodeType}' on bit-vector (uint/ulong) symbols is not supported: bit-vector arithmetic wraps, and overflow checking is not translated. Remove the checked context to solve with wrapping arithmetic.");
        }

        return bv(this.context, bvLeft, (BitVecExpr)right);
    }

    /// <summary>
    /// Translates a relational operator, choosing the ordered-arithmetic form or the
    /// <em>unsigned</em> bit-vector form from the operands' sort.
    /// </summary>
    /// <param name="expression">Binary expression.</param>
    /// <param name="arith">Builds the comparison for integer- or real-sorted operands.</param>
    /// <param name="bv">Builds the unsigned comparison for bit-vector operands.</param>
    /// <returns>Z3 expression handle.</returns>
    /// <remarks>
    /// Bit-vectors map from the unsigned CLR types, so the comparison is unsigned - <c>uint</c>
    /// order, not two's-complement signed order.
    /// </remarks>
    private Expr VisitComparison(BinaryExpression expression, Func<Context, ArithExpr, ArithExpr, BoolExpr> arith, Func<Context, BitVecExpr, BitVecExpr, BoolExpr> bv)
    {
        Expr left = Visit(expression.Left);
        Expr right = Visit(expression.Right);

        return left is BitVecExpr bvLeft
            ? bv(this.context, bvLeft, (BitVecExpr)right)
            : arith(this.context, (ArithExpr)left, (ArithExpr)right);
    }

    /// <summary>
    /// Translates <c>&amp;</c>, <c>|</c> and <c>^</c>, which C# uses for Boolean logic, integer
    /// bitwise arithmetic, and bit-vector bitwise arithmetic alike.
    /// </summary>
    /// <param name="expression">Binary expression.</param>
    /// <param name="op">The C# operator, for the diagnostic when the operands fit neither form.</param>
    /// <param name="boolOp">Builds the logical term for Boolean operands.</param>
    /// <param name="bvOp">Builds the bitwise term for bit-vector operands.</param>
    /// <returns>Z3 expression handle.</returns>
    /// <remarks>
    /// The operator is chosen from the operands' Z3 sort, not the expression node, which is the
    /// same for <c>bool &amp; bool</c>, <c>int &amp; int</c> and <c>uint &amp; uint</c>. Boolean
    /// operands give the logical operator and bit-vector operands the bitwise one. A plain
    /// integer symbol has neither - Z3's integer sort has no bitwise operations - so it is
    /// rejected with a message pointing at the unsigned types, rather than an
    /// <see cref="InvalidCastException"/> from inside the cast.
    /// </remarks>
    private Expr VisitBitwise(BinaryExpression expression, string op, Func<Context, BoolExpr, BoolExpr, BoolExpr> boolOp, Func<Context, BitVecExpr, BitVecExpr, BitVecExpr> bvOp)
    {
        Expr left = Visit(expression.Left);
        Expr right = Visit(expression.Right);

        return (left, right) switch
        {
            (BoolExpr boolLeft, BoolExpr boolRight) => boolOp(this.context, boolLeft, boolRight),
            (BitVecExpr bvLeft, BitVecExpr bvRight) => bvOp(this.context, bvLeft, bvRight),
            _ => throw new NotSupportedException(
                $"The '{op}' operator is supported on Boolean operands and on bit-vector (uint/ulong) symbols. It is not supported on plain integer symbols, whose Z3 sort has no bitwise operations."),
        };
    }

    /// <summary>
    /// Translates a shift, <c>&lt;&lt;</c> or <c>&gt;&gt;</c>, on a bit-vector.
    /// </summary>
    /// <param name="expression">Binary expression.</param>
    /// <param name="op">The C# operator, for the diagnostic.</param>
    /// <param name="bvOp">Builds the shift term from the value and the shift amount.</param>
    /// <returns>Z3 expression handle.</returns>
    /// <remarks>
    /// C# types the shift amount as <c>int</c>, so the right operand translates to an integer and
    /// is converted to a bit-vector of the value's width before the shift. Only a bit-vector value
    /// can be shifted; Z3's integer sort has no shift.
    /// <para>
    /// C# uses only the low bits of the count: five for a <c>uint</c>, six for a <c>ulong</c>, so
    /// <c>x &lt;&lt; 32</c> on a <c>uint</c> is <c>x</c>, and a negative count shifts by its low
    /// bits too. Z3 shifts by the whole count, and anything at or beyond the width gives 0, so the
    /// count is masked with the width minus one before the shift. The conversion to a bit-vector
    /// is modulo 2^width, so a negative count reaches the mask in two's complement, as it does in C#.
    /// </para>
    /// </remarks>
    private Expr VisitShift(BinaryExpression expression, string op, Func<Context, BitVecExpr, BitVecExpr, BitVecExpr> bvOp)
    {
        Expr value = Visit(expression.Left);
        Expr amount = Visit(expression.Right);

        if (value is not BitVecExpr bvValue)
        {
            throw new NotSupportedException($"The '{op}' shift operator is supported only on bit-vector (uint/ulong) symbols.");
        }

        BitVecExpr bvAmount = amount as BitVecExpr ?? this.context.MkInt2BV(bvValue.SortSize, (IntExpr)amount);
        BitVecExpr maskedAmount = this.context.MkBVAND(bvAmount, this.context.MkBV(bvValue.SortSize - 1, bvValue.SortSize));

        return bvOp(this.context, bvValue, maskedAmount);
    }

    /// <summary>
    /// Translates a conditional (ternary <c>?:</c>) expression.
    /// </summary>
    /// <param name="expression">Conditional expression.</param>
    /// <returns>Z3 expression handle.</returns>
    /// <remarks>
    /// Maps onto Z3's if-then-else term. The two branches must share a sort, which they do for
    /// any ternary the C# compiler accepts, since both arms are converted to a common type.
    /// </remarks>
    private Expr VisitConditional(ConditionalExpression expression)
    {
        Expr test = Visit(expression.Test);
        Expr ifTrue = Visit(expression.IfTrue);
        Expr ifFalse = Visit(expression.IfFalse);

        return this.context.MkITE((BoolExpr)test, ifTrue, ifFalse);
    }

    /// <summary>
    /// Translates a method call expression.
    /// </summary>
    /// <param name="call">Method call expression.</param>
    /// <returns>Z3 expression handle.</returns>
    private Expr VisitCall(MethodCallExpression call)
    {
        var method = call.Method;

        // Does the method have a rewriter attribute applied? IsDefined is checked first so a call
        // to an ordinary method - the common case, hit once per call node in every constraint -
        // does not allocate an attribute array; the attribute is read only when one is present.
        if (method.IsDefined(typeof(TheoremPredicateRewriterAttribute), false))
        {
            var rewriterAttr = method.GetCustomAttributes<TheoremPredicateRewriterAttribute>(false).Single();

            // Make sure the specified rewriter type implements the ITheoremPredicateRewriter.
            var rewriterType = rewriterAttr.RewriterType;

            if (!typeof(ITheoremPredicateRewriter).IsAssignableFrom(rewriterType))
            {
                throw new InvalidOperationException("Invalid predicate rewriter type definition. Did you implement ITheoremPredicateRewriter?");
            }

            // Assume a parameterless public constructor to new up the rewriter.
            var rewriter = (ITheoremPredicateRewriter)Activator.CreateInstance(rewriterType)!;

            // Make sure we don't get stuck when the rewriter just returned its input. Valid
            // rewriters should satisfy progress guarantees.
            var result = rewriter.Rewrite(call);

            if (result == call)
            {
                throw new InvalidOperationException("The expression tree rewriter of type " + rewriterType.Name + " did not perform any rewrite. Aborting compilation to avoid infinite looping.");
            }

            // Visit the rewritten expression.
            return Visit(result);
        }

        // The variadic "magic methods" - Distinct and the pseudo-Boolean trio - all take a
        // params array, so they share the argument extraction and differ only in the term built
        // from the materialised arguments.
        bool isDistinct = method.IsGenericMethod && method.GetGenericMethodDefinition() == DistinctMethod;

        if (isDistinct)
        {
            IEnumerable<Expression> distinctExps = MaterializeVariadicArguments(call.Arguments[0], method);

            IEnumerable<Expr> args = from Expression arg in distinctExps
                                     select Visit(arg);

            return this.context.MkDistinct(args.ToArray());
        }

        // The pseudo-Boolean trio. Each takes a params bool[] because PB indicators have to be
        // Boolean, and each maps onto native PB: sum(indicators) >= 1 for at-least-one,
        // sum(not indicators) >= n - 1 for at-most-one, and both for exactly-one. Native PB keeps
        // Z3's own propagation, where an Ite-and-add expansion does not.
        if (method == ExactlyOneMethod || method == AtMostOneMethod || method == AtLeastOneMethod)
        {
            // An empty params array is legal at the call site; MaterializeVariadicArguments reads it
            // off the NewArrayExpression like any other literal.
            List<BoolExpr> indicators = [];

            foreach (Expression argument in MaterializeVariadicArguments(call.Arguments[0], method))
            {
                indicators.Add(Visit(argument) as BoolExpr ?? throw new InvalidOperationException(
                    $"Z3Methods.{method.Name} indicators must be Boolean, got {argument.NodeType}."));
            }

            int count = indicators.Count;

            // The degenerate cases are decided, not translated: nothing can make one of zero
            // indicators true, and at most one of zero is vacuously true.
            if (count == 0)
            {
                return method == AtMostOneMethod ? this.context.MkTrue() : this.context.MkFalse();
            }

            int[] weights = new int[count];
            Array.Fill(weights, 1);

            if (method == AtLeastOneMethod)
            {
                return this.context.MkPBGe(weights, indicators.ToArray(), 1);
            }

            BoolExpr[] negated = new BoolExpr[count];
            for (int i = 0; i < count; i++)
            {
                negated[i] = this.context.MkNot(indicators[i]);
            }

            if (method == AtMostOneMethod)
            {
                return this.context.MkPBGe(weights, negated, count - 1);
            }

            return this.context.MkAnd(
                this.context.MkPBGe(weights, indicators.ToArray(), 1),
                this.context.MkPBGe(weights, negated, count - 1));
        }

        // The weighted band forms. Same indicators, unequal weights and an explicit bound, all of
        // which are host values here: the weights describe the group, they are not themselves
        // unknowns, so they are read off the tree rather than translated into terms.
        if (method == WeightedAtLeastMethod || method == WeightedAtMostMethod || method == WeightedExactlyMethod)
        {
            int bound = Convert.ToInt32(EvaluateToHostValue(call.Arguments[0]));

            int[] weights = EvaluateToHostValue(call.Arguments[1]) as int[] ?? throw new InvalidOperationException(
                $"Z3Methods.{method.Name} weights must be an int[] known at translation time, got {call.Arguments[1].NodeType}.");

            List<BoolExpr> indicators = [];

            foreach (Expression argument in MaterializeVariadicArguments(call.Arguments[2], method))
            {
                indicators.Add(Visit(argument) as BoolExpr ?? throw new InvalidOperationException(
                    $"Z3Methods.{method.Name} indicators must be Boolean, got {argument.NodeType}."));
            }

            if (weights.Length != indicators.Count)
            {
                throw new InvalidOperationException(
                    $"Z3Methods.{method.Name} has {weights.Length} weights for {indicators.Count} indicators.");
            }

            // The weighted sum of an empty group is 0, so the bound alone decides.
            if (indicators.Count == 0)
            {
                bool holds = method == WeightedAtLeastMethod ? bound <= 0
                    : method == WeightedAtMostMethod ? bound >= 0
                    : bound == 0;

                return holds ? this.context.MkTrue() : this.context.MkFalse();
            }

            if (method == WeightedAtLeastMethod)
            {
                return this.context.MkPBGe(weights, indicators.ToArray(), bound);
            }

            if (method == WeightedAtMostMethod)
            {
                return this.context.MkPBLe(weights, indicators.ToArray(), bound);
            }

            return this.context.MkPBEq(weights, indicators.ToArray(), bound);
        }

        if (method.Name.StartsWith("get_"))
        {
            // Assuming it's an indexed property
            string prop = method.Name[4..];
            var propinfo = method.DeclaringType?.GetProperty(prop);
            var target = call.Object;

            if (target != null)
            {
                var args = call.Arguments;
                var indexer = Expression.MakeIndex(target, propinfo, args);

                return Visit(indexer);
            }
        }

        throw new NotSupportedException("Unknown method call:" + method.ToString());
    }

    /// <summary>
    /// Evaluates an expression that must be a host value, not a theorem term.
    /// </summary>
    /// <param name="expression">The expression to evaluate.</param>
    /// <returns>Its value.</returns>
    /// <remarks>
    /// Used for the parts of a magic-method call that describe the constraint rather than
    /// participate in it - a bound, a weight array. The expression is folded first so that a literal,
    /// a <see cref="NewArrayExpression"/> of literals and a closure-captured member all reduce to the
    /// same constant. An expression that still depends on the theorem's parameter has no value and
    /// surfaces as an interpret failure, which is the wanted outcome: a symbolic weight is a
    /// different constraint, not this one.
    /// </remarks>
    private static object? EvaluateToHostValue(Expression expression)
    {
        if (expression is ConstantExpression constant)
        {
            return constant.Value;
        }

        // Same MiaPlaza 1.3 constraint as in MaterializeVariadicArguments: PartialEval only takes a
        // LambdaExpression, so the expression is wrapped and the folded body taken back off.
        Expression folded = PartialEvaluator.PartialEval(Expression.Lambda(expression), ExpressionInterpreter.Instance).Body;

        return folded is ConstantExpression foldedConstant
            ? foldedConstant.Value
            : ExpressionInterpreter.Instance.Interpret(folded);
    }

    /// <summary>
    /// Materialises the arguments of a variadic magic method into the expressions they stand for.
    /// </summary>
    /// <param name="itemsExpression">The <c>params</c> argument of the call.</param>
    /// <param name="method">The method being called, for the diagnostics.</param>
    /// <returns>One expression per argument.</returns>
    /// <remarks>
    /// A <c>params</c> argument arrives in one of two shapes: a <see cref="NewArrayExpression"/>,
    /// when the arguments are written out at the call site, or <c>Select(...).ToArray()</c> over a
    /// collection, when they are computed. The second is expanded here, one substituted-and-folded
    /// body per element, so the caller sees a flat list either way.
    /// </remarks>
    /// <exception cref="NotSupportedException">The argument has neither shape.</exception>
    private static IEnumerable<Expression> MaterializeVariadicArguments(Expression itemsExpression, MethodInfo method)
    {
        if (itemsExpression is NewArrayExpression arrExp)
        {
            return arrExp.Expressions;
        }

        if (itemsExpression is MethodCallExpression mExp
            && mExp.Method.IsGenericMethod
            && mExp.Method.GetGenericMethodDefinition() == EnumerableToArrayMethod
            && mExp.Arguments[0] is MethodCallExpression callerToArrayMethodExp
            && callerToArrayMethodExp.Method.IsGenericMethod
            && callerToArrayMethodExp.Method.GetGenericMethodDefinition() == EnumerableSelectMethod)
        {
            var selector = callerToArrayMethodExp.Arguments[1] as LambdaExpression
                ?? throw new NotSupportedException("Unsupported method call: " + method + " with a non-lambda selector.");

            // The source is any IEnumerable, not only an ICollection: Enumerable.Range, a Where
            // clause and a Select over either are all lazy, and none of them implements ICollection.
            // Concretising it once keeps the count and the walk consistent, and each element then
            // becomes a Constant the selector's parameter can be substituted with.
            object? source = ExpressionInterpreter.Instance.Interpret(callerToArrayMethodExp.Arguments[0]);

            if (source is not IEnumerable items)
            {
                throw new NotSupportedException("Unsupported method call: " + method + " over a source that is not enumerable.");
            }

            var caller = items.Cast<object>().ToList();
            var subExps = new List<Expression>(caller.Count);

            foreach (var item in caller)
            {
                var substitutedExpression = ParameterSubstituter.SubstituteParameter(selector, Expression.Constant(item));

                // SubstituteParameter yields the selector's body, which is not a lambda, but from
                // 1.3.0 PartialEval only accepts a LambdaExpression. Wrapping the body in a lambda
                // and taking the partially evaluated Body back off is the supported equivalent of
                // the overload that used to take a bare Expression. The body still references the
                // theorem's own parameter, which stays free in the wrapper - the evaluator leaves
                // parameter-dependent subtrees alone and folds only the closed ones, exactly as
                // before.
                var wrappedExpression = Expression.Lambda(substitutedExpression);
                var newlyFlattened = PartialEvaluator.PartialEval(wrappedExpression, ExpressionInterpreter.Instance).Body;
                subExps.Add(newlyFlattened);
            }

            return subExps;
        }

        throw new NotSupportedException("Unsupported method call: " + method + " with sub expression " + itemsExpression);
    }

    /// <summary>
    /// Translates a constant value into a Z3 term.
    /// </summary>
    /// <param name="val">The constant value.</param>
    /// <returns>Z3 expression handle.</returns>
    private Expr VisitConstantValue(object val)
    {
        TypeCode typeCode = Type.GetTypeCode(val.GetType());

        return typeCode switch
        {
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.Int64
                => this.context.MkInt(Convert.ToInt64(val)),

            // uint and ulong are bit-vectors of their width. See #99's bit-vector follow-up.
            TypeCode.UInt32 or TypeCode.UInt64
                => this.context.MkBV(Convert.ToUInt64(val), Theorem.BitVectorWidth(typeCode)!.Value),

            TypeCode.Boolean => this.context.MkBool((bool)val),

            // Invariant, not current: Z3's parser accepts only '.' as the decimal separator,
            // and about half of all cultures render 1.5 as something else. See #52.
            TypeCode.Single or TypeCode.Double or TypeCode.Decimal
                => this.context.MkReal(((IFormattable)val).ToString(null, CultureInfo.InvariantCulture)),

            // A DateTime is encoded as its ticks - 100ns intervals from 0001-01-01 - on the UTC
            // timeline, which covers the whole DateTime range. A Windows file time counted from
            // 1601 instead, so nothing earlier could be written or read. See #83.
            //
            // A Kind of Local is converted to UTC first; Unspecified is taken to be UTC already,
            // which is the convention ToFileTimeUtc had and the read path inverts. See #56.
            TypeCode.DateTime => this.context.MkInt(ToUtcTicks((DateTime)val)),

            TypeCode.String => this.context.MkString((string)val),

            _ => throw new NotSupportedException($"Unsupported constant {val}"),
        };
    }

    private Expr VisitIndex(IndexExpression expression, Func<Context, Expr, Expr[], Expr> ctor)
    {
        var args = expression.Arguments.Select(Visit).ToArray();
        return ctor(this.context, Visit(expression.Object!), args);
    }

    /// <summary>
    /// Translates a member expression - a symbol access on the environment, or a captured constant.
    /// </summary>
    /// <param name="member">Member expression.</param>
    /// <returns>Z3 expression handle.</returns>
    private Expr VisitMember(MemberExpression member)
    {
        // E.g. Symbols l = ...;
        //      theorem.Where(s => l.X1)
        //                         ^^
        List<MemberExpression> hierarchy = [];
        var mExp = member;
        hierarchy.Add(mExp);

        while (mExp.Expression is MemberExpression parent)
        {
            mExp = parent;
            hierarchy.Add(parent);
        }

        hierarchy.Reverse();

        var topMember = hierarchy.First();

        // A chain that starts at a constant or at a static member names a value, not a symbol, and
        // is read now and translated as a constant. A captured variable is a field on the
        // compiler's closure, which reaches here as a constant; a static field or property - such
        // as DateTime.MaxValue, which is static readonly rather than const, so the compiler leaves
        // it as a member access - has no instance at all. Each member is read from the value of
        // the one before it, so a chain such as holder.In.Value works at any length.
        if (topMember.Expression is ConstantExpression or null)
        {
            object? value = (topMember.Expression as ConstantExpression)?.Value;

            foreach (MemberExpression link in hierarchy)
            {
                if (value is null && link.Expression is not null)
                {
                    throw new NotSupportedException($"Could not reduce '{member}': '{link.Expression}' is null.");
                }

                value = link.Member switch
                {
                    PropertyInfo property => property.GetValue(value),
                    FieldInfo field => field.GetValue(value),
                    _ => throw new NotSupportedException($"Unsupported member '{link.Member.Name}' in '{member}'."),
                };
            }

            return VisitConstantValue(value ?? throw new NotSupportedException($"Could not reduce '{member}': its value is null."));
        }

        // Only members we allow currently are direct accesses to the theorem's variables
        // in the environment type. So we just try to find the mapping from the environment
        // bindings table.
        Environment subEnv = this.environment;

        foreach (var memberExpression in hierarchy)
        {
            // Nullability rules require us to give TryGetValue a nullable holder because it
            // might not succeed. However, C#'s flow analysis is able to determine that if we
            // make it past this if statement, the result definitely wasn't null, so it is
            // happy for us to assign it into the never-null subEnv.
            Environment? nextSubEnv;
            if (!((memberExpression.Member is PropertyInfo property && subEnv.Properties.TryGetValue(property, out nextSubEnv)) ||
                    (memberExpression.Member is FieldInfo field && subEnv.Properties.TryGetValue(field, out nextSubEnv))))
            {
                throw new NotSupportedException("Unknown parameter encountered: " + member.Member.Name + ".");
            }
            subEnv = nextSubEnv;
        }

        return subEnv.Expr!;
    }

    /// <summary>
    /// Translates a unary expression, transforming the translated operand with <paramref name="ctor"/>.
    /// </summary>
    /// <param name="expression">Unary expression.</param>
    /// <param name="ctor">Combines the context and the recursively translated operand.</param>
    /// <returns>Z3 expression handle.</returns>
    private Expr VisitUnary(UnaryExpression expression, Func<Context, Expr, Expr> ctor)
    {
        return ctor(this.context, Visit(expression.Operand));
    }

    /// <summary>
    /// The ticks of <paramref name="value"/> on the UTC timeline, which is how a
    /// <see cref="DateTime"/> is encoded for Z3.
    /// </summary>
    /// <remarks>
    /// A <see cref="DateTimeKind.Local"/> value is converted to UTC; an
    /// <see cref="DateTimeKind.Unspecified"/> one is taken to be UTC already, as
    /// <see cref="DateTime.ToFileTimeUtc"/> - the previous encoding - did. The read path in
    /// <c>Theorem</c> produces a <see cref="DateTimeKind.Utc"/> value from the same ticks.
    /// See #56 and #83.
    /// </remarks>
    internal static long ToUtcTicks(DateTime value)
    {
        return value.Kind == DateTimeKind.Local ? value.ToUniversalTime().Ticks : value.Ticks;
    }
}
