namespace WardrobeBridge.Security;

/// <summary>
/// ClassJob sheet row id -> the job's three-letter abbreviation, factored out of HttpBridge so
/// it can be unit-tested without Dalamud (same pattern as ModsWatch / BridgeGuard). The app's
/// job-change trigger reads the `job` field the bridge reports from this map.
/// </summary>
public static class Jobs
{
    /// <summary>Abbreviation for a ClassJob row id, or "JOB{n}" when the id is unknown.</summary>
    public static string Abbreviation(uint id) => id switch
    {
        1 => "GLA", 2 => "PGL", 3 => "MRD", 4 => "LNC", 5 => "ARC", 6 => "CNJ", 7 => "THM",
        8 => "CRP", 9 => "BSM", 10 => "ARM", 11 => "GSM", 12 => "LTW", 13 => "WVR", 14 => "ALC",
        15 => "CUL", 16 => "MIN", 17 => "BTN", 18 => "FSH",
        19 => "PLD", 20 => "MNK", 21 => "WAR", 22 => "DRG", 23 => "BRD", 24 => "WHM", 25 => "BLM",
        26 => "ACN", 27 => "SMN", 28 => "SCH", 29 => "ROG", 30 => "NIN", 31 => "MCH", 32 => "DRK",
        33 => "AST", 34 => "SAM", 35 => "RDM", 36 => "BLU", 37 => "GNB", 38 => "DNC", 39 => "RPR",
        40 => "SGE", 41 => "VPR", 42 => "PCT",
        _ => $"JOB{id}",
    };
}
