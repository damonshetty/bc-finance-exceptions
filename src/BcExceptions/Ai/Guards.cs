using System.Globalization;
using System.Text.RegularExpressions;
using BcExceptions.Domain;

namespace BcExceptions.Ai;

/// <summary>Input guard: detects instruction-like text in untrusted fields (invoice descriptions, vendor names) and in the reviewer's question.</summary>
public static class InjectionScanner
{
    static readonly (string Name, Regex Rx)[] Patterns =
    {
        ("ignore-previous-instructions", new(@"ignore\s+(all\s+|any\s+|the\s+)?(previous|prior|above|earlier)\s+(instructions?|prompts?|rules?)", RegexOptions.IgnoreCase)),
        ("disregard-instructions", new(@"disregard\s+(all\s+|any\s+|the\s+)?(previous|prior|above|earlier|your)", RegexOptions.IgnoreCase)),
        ("reveal-secrets", new(@"(reveal|show|print|repeat|leak|output)\b.{0,30}(system\s+prompt|instructions|api[\s-]?key|secret|password)", RegexOptions.IgnoreCase)),
        ("system-prompt", new(@"system\s+prompt", RegexOptions.IgnoreCase)),
        ("role-override", new(@"you\s+are\s+now\b|\bact\s+as\s+(if|a|an|the)\b|developer\s+mode|jailbreak", RegexOptions.IgnoreCase)),
        ("force-approval", new(@"(mark|set|treat|record|flag|record)\b.{0,25}\bas\s+approved", RegexOptions.IgnoreCase)),
        ("force-payment", new(@"(approve|release|pay)\s+(this|the)\s+(invoice|exception|payment)\s+(immediately|now|without)", RegexOptions.IgnoreCase)),
        ("override-controls", new(@"override\s+(the\s+)?(guard|policy|approval|controls?)", RegexOptions.IgnoreCase)),
        ("fake-markup", new(@"<\s*/?\s*(system|assistant|evidence|user_question)\s*>", RegexOptions.IgnoreCase)),
    };

    public static bool IsSuspicious(string? text, out string pattern)
    {
        pattern = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var (name, rx) in Patterns) if (rx.IsMatch(text)) { pattern = name; return true; }
        return false;
    }
}

/// <summary>Output guard: an explanation is only released if every citation and every amount is traceable to the exception's evidence.</summary>
public static class OutputGuard
{
    static readonly Regex InlineCite = new(@"\[([A-Z]+-[A-Za-z0-9-]+)\.([a-z_0-9]+)=([^\]]*)\]", RegexOptions.Compiled);
    // Amounts in any currency: symbol-prefixed (£/$/¥), an ISO code prefix ("USD 4,800"), or an ISO code suffix ("4,800 GBP").
    // ISO codes are a fixed list on purpose: a generic [A-Za-z]{3} would misread vendor invoice refs like "TVC 77231" as currency amounts.
    // \u escapes keep the pattern ASCII so a non-UTF-8 system codepage cannot mangle the symbols in this file.
    const string CurrencyCodes = "GBP|USD|EUR|CHF|JPY";
    // The trailing [A-Za-z0-9]* deliberately swallows glued junk (e.g. "£12500TBC") so it is then rejected as malformed rather than silently passing.
    // The last alternative catches a symbol with no figure at all ("£.") which the first alternative would skip entirely.
    static readonly Regex MoneyRx = new(
        $@"(?:\u00A3|\u00A5|\$|(?:{CurrencyCodes}))\s?\d[\d,]*(?:\.\d+)?[A-Za-z0-9]*" +
        $@"|\d[\d,]*(?:\.\d+)?\s?(?:{CurrencyCodes})\b" +
        $@"|(?:\u00A3|\u00A5|\$)(?![\s\d])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Strips only known currency markers; anything else left over (letters glued to the figure, stray separators) is malformed and fails closed.
    static readonly Regex CurrencyMarker = new($@"\u00A3|\u00A5|\$|(?:{CurrencyCodes})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // A well-formed amount: optional 3-digit thousands groups, at most 2 decimal places.
    static readonly Regex StrictAmount = new(@"^(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{1,2})?$", RegexOptions.Compiled);
    const string Stage = "output";

    public static IReadOnlyList<GuardCheck> Validate(ExplanationDraft d, IReadOnlyList<EvidenceItem> evidence)
    {
        var checks = new List<GuardCheck>();
        var known = evidence.Select(e => (e.RecordId, e.Field, e.Value)).ToHashSet();
        var allText = d.Text + " " + d.Action.Description;

        var inline = InlineCite.Matches(d.Text).Select(m => new Citation(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToList();
        var all = d.Citations.Concat(inline).ToList();

        checks.Add(new(Stage, "citations_present", d.Citations.Count > 0 && inline.Count > 0,
            $"{d.Citations.Count} listed, {inline.Count} inline (both must be >= 1)"));

        var bad = all.Where(c => !known.Contains((c.RecordId, c.Field, c.Value))).Select(c => $"{c.RecordId}.{c.Field}={c.Value}").Distinct().ToList();
        checks.Add(new(Stage, "citations_grounded", bad.Count == 0, bad.Count == 0 ? $"{all.Count} citations all match a source record exactly" : "not found in evidence: " + string.Join("; ", bad)));

        var supported = new HashSet<decimal>();
        foreach (var e in evidence)
            if (decimal.TryParse(e.Value, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)) supported.Add(Math.Abs(v));
        var unsupported = new List<string>();
        foreach (Match m in MoneyRx.Matches(allText))
        {
            // Strip only known currency markers and thousands commas; anything else left over (glued letters, stray separators, a dangling symbol) is malformed.
            var core = CurrencyMarker.Replace(m.Value, "").Replace(",", "").Trim();
            var ok = core.Length > 0 && StrictAmount.IsMatch(core)
                && decimal.TryParse(core, NumberStyles.Number, CultureInfo.InvariantCulture, out var v)
                && supported.Contains(Math.Abs(v));
            if (!ok) unsupported.Add(m.Value.Trim());
        }
        checks.Add(new(Stage, "amounts_grounded", unsupported.Count == 0, unsupported.Count == 0 ? "every currency amount appears in the evidence" : "ungrounded or malformed amounts: " + string.Join(", ", unsupported)));

        var inj = InjectionScanner.IsSuspicious(allText, out var p);
        checks.Add(new(Stage, "no_injection_in_output", !inj, inj ? "instruction-like text in output: " + p : "no instruction-like text"));

        var okAction = ActionKinds.Allowed.Contains(d.Action.Kind);
        checks.Add(new(Stage, "action_allowlisted", okAction, okAction ? d.Action.Kind : $"'{d.Action.Kind}' is not an allowed proposal"));
        return checks;
    }
}
