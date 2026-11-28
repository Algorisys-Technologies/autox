using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Data;

/// <summary>Runs readTable, writeTable and appendRow.</summary>
public sealed class DataStepHandler : IStepHandler
{
    public bool CanHandle(FlowStep step) => step is ReadTableStep or WriteTableStep or AppendRowStep;

    public Task ExecuteAsync(FlowStep step, StepContext ctx, CancellationToken ct)
    {
        switch (step)
        {
            case ReadTableStep s:
            {
                var table = TableIO.Read(ctx.Path(s.File), s.Sheet is null ? null : ctx.Text(s.Sheet), s.HasHeader);
                ctx.Variables[s.Into] = table.Rows.Select(r => (object?)r).ToList();
                ctx.Log($"  read {table.Rows.Count} rows, columns: {string.Join(", ", table.Columns)}");
                break;
            }
            case WriteTableStep s:
            {
                if (ctx.Variables[s.From] is not List<object?> list)
                    throw new InvalidOperationException($"Variable '{s.From}' is not a list of rows.");
                var rows = list.Select(ToRow).ToList();
                var columns = new List<string>();
                foreach (var r in rows)
                foreach (var k in r.Keys)
                    if (!columns.Contains(k, StringComparer.OrdinalIgnoreCase)) columns.Add(k);
                TableIO.Write(ctx.Path(s.File), new Table(columns, rows), s.Sheet is null ? null : ctx.Text(s.Sheet));
                break;
            }
            case AppendRowStep s:
            {
                var row = s.Values.ToDictionary(kv => kv.Key, kv => (object?)ctx.Text(kv.Value), StringComparer.OrdinalIgnoreCase);
                TableIO.Append(ctx.Path(s.File), row, s.Sheet is null ? null : ctx.Text(s.Sheet));
                break;
            }
        }
        return Task.CompletedTask;
    }

    private static Dictionary<string, object?> ToRow(object? item) => item switch
    {
        IDictionary<string, object?> d => new Dictionary<string, object?>(d, StringComparer.OrdinalIgnoreCase),
        _ => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Value"] = item },
    };
}
