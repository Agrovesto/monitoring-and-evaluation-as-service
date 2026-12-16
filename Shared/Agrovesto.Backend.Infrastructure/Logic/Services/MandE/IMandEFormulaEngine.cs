using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Agrovesto.Backend.Infrastructure.Logic.Services.MandE
{
    public interface IMandEFormulaEngine
    {
        decimal Evaluate(string formula, Dictionary<string, decimal> values);
        void Validate(
        string formula,
        string fieldKey,
        IEnumerable<MandEDataFieldDefinition> existingFields
    );
    }


    public class MandEFormulaEngine : IMandEFormulaEngine
    {
        private static readonly Regex TokenRegex =
        new(@"\b[a-zA-Z_][a-zA-Z0-9_]*\b", RegexOptions.Compiled);

        public void Validate(
        string formula,
        string fieldKey,
        IEnumerable<MandEDataFieldDefinition> fields)
        {
            var keys = fields.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var referencedKeys = TokenRegex.Matches(formula)
                .Select(m => m.Value)
                .Where(k => !decimal.TryParse(k, out _))
                .ToList();

            // Self-reference
            if (referencedKeys.Contains(fieldKey, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Formula cannot reference itself.");

            // Missing fields
            var missing = referencedKeys.Where(k => !keys.Contains(k)).Distinct().ToList();
            if (missing.Any())
                throw new InvalidOperationException($"Unknown fields in formula: {string.Join(", ", missing)}");

            // Circular dependency
            var computedFields = fields
                .Where(f => f.IsComputed)
                .ToDictionary(f => f.Key, f => f.Formula!);

            DetectCircular(fieldKey, formula, computedFields);
        }

        private void DetectCircular(
            string newKey,
            string formula,
            Dictionary<string, string> computed)
        {
            // 'visiting' tracks the current DFS path, 'visited' everything already proven
            // cycle-free. A diamond (a -> b, a -> c, b -> d, c -> d) is legal and must not
            // be reported as circular; only revisiting a node on the current path is a cycle.
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Visit(string key)
            {
                if (string.IsNullOrEmpty(key))
                    return;

                if (stack.Contains(key))
                    throw new InvalidOperationException("Circular formula dependency detected.");

                if (!visited.Add(key) || !computed.TryGetValue(key, out var expression))
                    return;

                stack.Add(key);

                foreach (var dep in Regex.Matches(expression!, @"\b[a-zA-Z_]\w*\b").Select(m => m.Value))
                    Visit(dep);

                stack.Remove(key);
            }

            // Validate the new/updated expression through the same path.
            computed[newKey] = formula;
            Visit(newKey);
        }
        public decimal Evaluate(string formula, Dictionary<string, decimal> values)
        {
            var expr = formula;

            foreach (var kv in values)
            {
                expr = Regex.Replace(
                    expr,
                    $@"\b{kv.Key}\b",
                    kv.Value.ToString(CultureInfo.InvariantCulture)
                );
            }

            var table = new DataTable();
            return Convert.ToDecimal(table.Compute(expr, ""));
        }

    }
}
