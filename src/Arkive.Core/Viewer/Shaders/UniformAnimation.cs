namespace Arkive.Core.Viewer.Shaders;

public sealed record UniformNode(string Op, float[]? Value = null, int[]? Args = null, int Count = 0);

/// <summary>Time-dependent arithmetic for a material register, with static branches evaluated once.</summary>
public sealed record UniformAnimation(int Slot, int Width, IReadOnlyList<UniformNode> Nodes)
{
    internal static bool UsesTime(UniformExpression expression) => expression switch
    {
        UniformTime => true,
        UniformAppend a => UsesTime(a.A) || UsesTime(a.B),
        UniformMath m => UsesTime(m.A) || UsesTime(m.B),
        UniformUnary u => UsesTime(u.X),
        UniformClamp c => UsesTime(c.X) || UsesTime(c.Minimum) || UsesTime(c.Maximum),
        _ => false
    };

    internal static IReadOnlyList<UniformNode> Bind(UniformExpression expression, Func<string, float[]?> vector, Func<string, float?> scalar)
    {
        var nodes = new List<UniformNode>();
        int Child(UniformExpression e)
        {
            nodes.Add(Node(e));
            return nodes.Count - 1;
        }
        UniformNode Node(UniformExpression e) => !UsesTime(e)
            ? new("constant", UniformExpressionEvaluator.Evaluate(e, vector, scalar)) : e switch
        {
            UniformTime => new("time"),
            UniformAppend a => new("append", Args: [Child(a.A), Child(a.B)], Count: Math.Clamp(a.ComponentsA, 0, 4)),
            UniformMath m => new("math", Args: [Child(m.A), Child(m.B)], Count: m.Operation),
            UniformClamp c => new("clamp", Args: [Child(c.X), Child(c.Minimum), Child(c.Maximum)]),
            UniformUnary u => new(u.Function, Args: [Child(u.X)]),
            _ => throw new InvalidDataException("Unsupported animated uniform.")
        };
        Child(expression);
        return nodes;
    }
}
