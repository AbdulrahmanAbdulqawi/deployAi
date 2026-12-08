using System.Globalization;
using DeployAI.Core.Deployments;

namespace DeployAI.Core.Detection;

/// <summary>
/// Applies one project's stored choices to the override-free <see cref="DetectionResult"/> (DD-5,
/// research §6.1 step 12). Pure: the same result and overrides always give the same answer, and the
/// input is never changed.
/// </summary>
/// <remarks>
/// <para>
/// "Change how this deploys" used to replace a target's stored config wholesale: one edit dropped the
/// compose, domain and port fields alongside it. An override is therefore one field of one unit, and
/// applying it touches that field and nothing else. A choice that no longer fits the repository is
/// never dropped silently and never applied silently: it becomes an <see cref="Ambiguity"/>, a question
/// the user is asked again, and it is left out of <see cref="DetectionResult.OverridesApplied"/>.
/// </para>
/// <para>
/// This runs after detection, never inside it, so the result detection caches per <c>(repo, sha)</c>
/// is the same for every project on the repository (<see cref="IDetectionPipeline"/>).
/// </para>
/// </remarks>
public static class DetectionOverrides
{
    /// <summary>
    /// <paramref name="raw"/> with <paramref name="overrides"/> applied field by field.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>An override targets the deployable whose app root equals its unit path, both in
    /// <see cref="RepositoryPath"/> form. When a project holds two for one unit and field, the most
    /// recently set wins.</item>
    /// <item>Each field goes through <see cref="OverrideApplication.Apply{T}"/> with an invariant
    /// parser: <see cref="SpecOverrideFields.Port"/> is an integer from 1 to 65535,
    /// <see cref="SpecOverrideFields.Role"/> a <see cref="UnitRole"/> name or a
    /// <see cref="DeploymentPartRoles"/> string (any case), <see cref="SpecOverrideFields.Deploy"/>
    /// <c>true</c> or <c>false</c>, and every other field a string. A value that no longer parses
    /// leaves the field <see cref="DetectionStatus.Inconclusive"/> and asks again.</item>
    /// <item>An applied override answers the question it was the answer to: ambiguities on the same
    /// field and unit are removed. A role override also makes the unit's confidence 1.</item>
    /// <item><see cref="SpecOverrideFields.Deploy"/> <c>false</c> removes the deployable but keeps the
    /// unit, and with it every question about that unit; the unit's other overrides lie dormant until it
    /// deploys again. <c>true</c> makes the confidence 1 and removes the deploy questions that name the
    /// unit, as its path or as a candidate.</item>
    /// <item>An override for a unit that is gone, or no longer deploys, is not applied; it becomes a
    /// question. The one exception is <c>deploy=false</c> on a unit that is present and not deployable:
    /// the result already says what the user chose, so there is nothing to ask.</item>
    /// <item>The plan shape is chosen again (<see cref="DetectionPlan.Choose"/>) over the deployables the
    /// overrides leave, with every unit given <c>deploy=true</c> taken as the answer for its role. The
    /// plan questions detection raised are replaced by the ones this choice raises.</item>
    /// <item><see cref="SpecOverrideFields.Solution"/> is not applied yet: choosing a solution means
    /// re-mapping the .NET projects into units, which lands in a later change. It is recorded as a
    /// question that says so.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="raw"/> already carries overrides. Overrides go onto the override-free result once.
    /// </exception>
    public static DetectionResult Apply(DetectionResult raw, IReadOnlyList<SpecOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(overrides);
        if (raw.OverridesApplied is { Count: > 0 })
            throw new ArgumentException(
                "Overrides are applied to the override-free result, Detect(snapshot, []); this one already carries some.",
                nameof(raw));
        if (overrides.Count == 0)
            return raw;

        // The plan is a function of the deployables, so it is chosen again over what the answers leave.
        // Its own questions from detection come off first: an answered one must not outlive its answer,
        // and one still unanswered is asked again below by the same choice.
        var covering = ComposeCoveringOf(raw);
        var rawPlan = DetectionPlan.Choose(raw.Deployables, raw.Units, raw.Ambiguities, NoChoices, covering);

        var state = new State(raw, raw.Ambiguities.Where(a => !rawPlan.Ambiguities.Any(p => SameQuestion(a, p))));
        foreach (var ov in Order(overrides))
            state.Apply(ov);

        var open = state.Ambiguities.Concat(state.Added).ToList();
        var chosenByUser = state.Applied
            .Where(o => o.Field == SpecOverrideFields.Deploy
                        && string.Equals(o.Value?.Trim(), SpecOverrideFields.DeployTrue, StringComparison.OrdinalIgnoreCase))
            .Select(o => PathKey(o.UnitPath))
            .ToHashSet(StringComparer.Ordinal);
        var plan = DetectionPlan.Choose(state.Deployables, raw.Units, open, chosenByUser, covering);

        return raw with
        {
            Deployables = state.Deployables.ToArray(),
            Ambiguities = open.Concat(plan.Ambiguities).ToArray(),
            OverridesApplied = state.Applied.ToArray(),
            PlanShape = plan.Shape,
            ComposePath = plan.ComposePath,
        };
    }

    /// <summary>
    /// The evidence <see cref="Apply"/> compares an override of <paramref name="field"/> against: the
    /// evidence of exactly the <see cref="DetectedValue{T}"/> it hands
    /// <see cref="OverrideApplication.Apply{T}"/> for that field. Its
    /// <see cref="EvidenceFingerprint"/> is what is stored when the user chooses.
    /// </summary>
    /// <remarks>
    /// <see cref="SpecOverrideFields.Role"/> and <see cref="SpecOverrideFields.Deploy"/> carry no evidence
    /// of their own on a <see cref="DeployableUnit"/>, so they rest on none, and
    /// <see cref="SpecOverrideFields.Solution"/> is not applied yet. One map, used at set time and at
    /// apply time: two would drift, and every choice would read "your repository changed" forever.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="field"/> is not a <see cref="SpecOverrideFields"/> field.</exception>
    public static IReadOnlyList<Evidence> EvidenceFor(DeployableUnit unit, string field) => FieldState(unit, field).Evidence;

    /// <summary>
    /// What <paramref name="unit"/> says about <paramref name="field"/>: its evidence (see
    /// <see cref="EvidenceFor"/>) and, for a field that is a <see cref="DetectedValue{T}"/>, its status
    /// and <see cref="DetectedValue{T}.RepositoryChangedSinceChosen"/>. Both are <c>null</c> for role
    /// and deploy, which are not detected values.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="field"/> is not a <see cref="SpecOverrideFields"/> field.</exception>
    public static DetectedFieldState FieldState(DeployableUnit unit, string field)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return field switch
        {
            SpecOverrideFields.Port => Of(unit.Run.Port),
            SpecOverrideFields.Framework => Of(unit.Framework),
            SpecOverrideFields.BuildContext => Of(unit.Build.BuildContext),
            SpecOverrideFields.WorkingDirectory => Of(unit.Build.WorkingDirectory),
            SpecOverrideFields.InstallCommand => Of(unit.Build.InstallCommand),
            SpecOverrideFields.BuildCommand => Of(unit.Build.BuildCommand),
            SpecOverrideFields.OutputDirectory => Of(unit.Build.OutputDirectory),
            SpecOverrideFields.DockerfilePath => Of(unit.Build.DockerfilePath),
            SpecOverrideFields.StartCommand => Of(unit.Run.StartCommand),
            SpecOverrideFields.HealthPath => Of(unit.Run.HealthPath),
            SpecOverrideFields.Role or SpecOverrideFields.Deploy or SpecOverrideFields.Solution =>
                new DetectedFieldState(Array.Empty<Evidence>(), null, null),
            _ => throw new ArgumentException($"'{field}' is not a field a choice can be made for.", nameof(field)),
        };
    }

    private static DetectedFieldState Of<T>(DetectedValue<T> value) =>
        new(value.Evidence ?? Array.Empty<Evidence>(), value.Status, value.RepositoryChangedSinceChosen);

    /// <summary>
    /// Whether <paramref name="value"/> is a choice <see cref="Apply"/> would apply to
    /// <paramref name="field"/>, through the same parsers; <paramref name="error"/> says why not, in
    /// words a user can read. Refusing it when the user chooses beats storing it and turning it into a
    /// question on the next deploy.
    /// </summary>
    public static bool TryValidate(string field, string value, out string? error)
    {
        if (field is null || IndexOf(SpecOverrideFields.All, field) < 0)
        {
            error = $"'{field}' is not a setting a choice can be made for; it is one of {string.Join(", ", SpecOverrideFields.All)}.";
            return false;
        }

        if (field == SpecOverrideFields.Solution)
        {
            error = "Choosing a solution is not supported yet: applying it means re-mapping the .NET projects into units, "
                    + "which lands in a later change.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            error = $"Choose a value for {field}. To go back to what DeployAI detects, remove the choice instead.";
            return false;
        }

        try
        {
            _ = field switch
            {
                SpecOverrideFields.Port => (object)ParsePort(value),
                SpecOverrideFields.Role => ParseRole(value),
                SpecOverrideFields.Deploy => ParseDeploy(value),
                _ => ParseString(value),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            error = $"'{value}' cannot be used for {field}: {FirstLine(ex.Message)}.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>The parser's own words, without the " (Parameter 'value')" and "Actual value was" tails.</summary>
    private static string FirstLine(string message) =>
        message.Split('\n', 2)[0].Split(" (Parameter", 2)[0].Trim().TrimEnd('.');

    private static readonly IReadOnlySet<string> NoChoices = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Whether the compose file detection chose still covers a plan. The result keeps only the file's
    /// path, not its services, but detection chose it because it built every one of the plan's members
    /// as its own service, and any subset of those it still builds. A member detection did not cover
    /// (one the user brought in) is not known to be in it, so that plan is not a compose plan.
    /// </summary>
    private static Func<IReadOnlyList<DeployableUnit>, string?> ComposeCoveringOf(DetectionResult raw)
    {
        if (raw.PlanShape != DeploymentPlanKind.CoolifyCompose || raw.ComposePath is not { } path)
            return _ => null;
        var covered = DetectionPlan.Members(raw.Deployables, raw.Units, NoChoices)
            .Select(d => d.AppRoot)
            .ToHashSet(StringComparer.Ordinal);
        return members => members.All(m => covered.Contains(m.AppRoot)) ? path : null;
    }

    private static bool SameQuestion(Ambiguity a, Ambiguity b) =>
        a.Field == b.Field
        && a.UnitPath == b.UnitPath
        && a.Reason == b.Reason
        && (a.Candidates ?? []).SequenceEqual(b.Candidates ?? [], StringComparer.Ordinal);

    /// <summary>
    /// One override per unit and field, the most recently set winning, in an order that does not
    /// depend on how they arrived: by unit, then deploy, then role, then the other fields.
    /// </summary>
    private static IEnumerable<SpecOverride> Order(IReadOnlyList<SpecOverride> overrides) =>
        overrides
            .Where(o => o is not null)
            .GroupBy(o => (Unit: PathKey(o.UnitPath), Field: o.Field ?? string.Empty))
            .Select(g => g
                .OrderByDescending(o => o.SetAt)
                .ThenBy(o => o.Value, StringComparer.Ordinal)
                .ThenBy(o => o.EvidenceFingerprint, StringComparer.Ordinal)
                .ThenBy(o => o.SetBy, StringComparer.Ordinal)
                .First())
            .OrderBy(o => PathKey(o.UnitPath), StringComparer.Ordinal)
            .ThenBy(o => FieldRank(o.Field))
            .ThenBy(o => o.Field, StringComparer.Ordinal);

    private static int FieldRank(string? field)
    {
        if (field == SpecOverrideFields.Deploy)
            return 0;
        if (field == SpecOverrideFields.Role)
            return 1;
        var index = field is null ? -1 : IndexOf(SpecOverrideFields.All, field);
        return index < 0 ? int.MaxValue : 2 + index;
    }

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>The path in contract form; a path that does not normalise (a <c>..</c>) is kept as given and matches no unit.</summary>
    private static string PathKey(string? path) => RepositoryPath.Normalize(path) ?? path ?? string.Empty;

    // ---- parsers ------------------------------------------------------------------------------

    private static string ParseString(string value) => value;

    private static int ParsePort(string value)
    {
        var port = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(value), port, "a port is a number from 1 to 65535");
        return port;
    }

    private static UnitRole ParseRole(string value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (DeploymentPartRoles.Is(text, DeploymentPartRoles.Website))
            return UnitRole.Website;
        if (DeploymentPartRoles.Is(text, DeploymentPartRoles.Server))
            return UnitRole.Server;

        // Matched by name only: Enum.Parse would also take "1", or any number at all.
        foreach (var role in Enum.GetValues<UnitRole>())
        {
            if (string.Equals(role.ToString(), text, StringComparison.OrdinalIgnoreCase))
                return role;
        }

        throw new FormatException(
            "a role is one of " + string.Join(", ", Enum.GetValues<UnitRole>().Select(RoleText)));
    }

    private static bool ParseDeploy(string value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (string.Equals(text, SpecOverrideFields.DeployTrue, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(text, SpecOverrideFields.DeployFalse, StringComparison.OrdinalIgnoreCase))
            return false;
        throw new FormatException(
            $"the choice is '{SpecOverrideFields.DeployTrue}' or '{SpecOverrideFields.DeployFalse}'");
    }

    private static string RoleText(UnitRole role) => role.ToString().ToLowerInvariant();

    // ---- application --------------------------------------------------------------------------

    /// <summary>The working copy one <see cref="Apply"/> call builds; the input's lists are only read.</summary>
    private sealed class State(DetectionResult raw, IEnumerable<Ambiguity> ambiguities)
    {
        private readonly HashSet<string> _units = raw.Units
            .Select(u => RepositoryPath.Normalize(u.AppRoot))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        private readonly HashSet<string> _notDeployed = new(StringComparer.Ordinal);

        public List<DeployableUnit> Deployables { get; } = raw.Deployables.ToList();

        public List<Ambiguity> Ambiguities { get; } = ambiguities.ToList();

        public List<Ambiguity> Added { get; } = [];

        public List<SpecOverride> Applied { get; } = [];

        public void Apply(SpecOverride ov)
        {
            var unit = PathKey(ov.UnitPath);
            var field = ov.Field ?? string.Empty;

            if (field == SpecOverrideFields.Solution)
            {
                Ask(field, unit, [ov.Value],
                    $"You chose the solution '{ov.Value}', which is not supported yet: applying it means re-mapping "
                    + "the .NET projects into units, which lands in a later change. It was not applied.");
                return;
            }

            if (IndexOf(SpecOverrideFields.All, field) < 0)
            {
                Ask(field, unit, [ov.Value],
                    $"You chose '{ov.Value}' for '{field}' on '{unit}', a setting DeployAI does not recognise. It was not applied.");
                return;
            }

            // The user chose not to deploy this unit; its other settings wait until it deploys again.
            if (_notDeployed.Contains(unit))
                return;

            var index = Deployables.FindIndex(d => string.Equals(RepositoryPath.Normalize(d.AppRoot), unit, StringComparison.Ordinal));
            if (index < 0)
            {
                NotDeployable(ov, unit, field);
                return;
            }

            var current = Deployables[index];
            switch (field)
            {
                case SpecOverrideFields.Deploy:
                    ApplyDeploy(ov, unit, index, current);
                    return;
                case SpecOverrideFields.Role:
                    ApplyRole(ov, unit, index, current);
                    return;
                case SpecOverrideFields.Port:
                    Set(ov, unit, index, current.Run.Port, ParsePort, v => current with { Run = current.Run with { Port = v } });
                    return;
                case SpecOverrideFields.Framework:
                    Set(ov, unit, index, current.Framework, ParseString, v => current with { Framework = v });
                    return;
                case SpecOverrideFields.BuildContext:
                    Set(ov, unit, index, current.Build.BuildContext, ParseString, v => current with { Build = current.Build with { BuildContext = v } });
                    return;
                case SpecOverrideFields.WorkingDirectory:
                    Set(ov, unit, index, current.Build.WorkingDirectory, ParseString, v => current with { Build = current.Build with { WorkingDirectory = v } });
                    return;
                case SpecOverrideFields.InstallCommand:
                    Set(ov, unit, index, current.Build.InstallCommand, ParseString, v => current with { Build = current.Build with { InstallCommand = v } });
                    return;
                case SpecOverrideFields.BuildCommand:
                    Set(ov, unit, index, current.Build.BuildCommand, ParseString, v => current with { Build = current.Build with { BuildCommand = v } });
                    return;
                case SpecOverrideFields.OutputDirectory:
                    Set(ov, unit, index, current.Build.OutputDirectory, ParseString, v => current with { Build = current.Build with { OutputDirectory = v } });
                    return;
                case SpecOverrideFields.DockerfilePath:
                    Set(ov, unit, index, current.Build.DockerfilePath, ParseString, v => current with { Build = current.Build with { DockerfilePath = v } });
                    return;
                case SpecOverrideFields.StartCommand:
                    Set(ov, unit, index, current.Run.StartCommand, ParseString, v => current with { Run = current.Run with { StartCommand = v } });
                    return;
                case SpecOverrideFields.HealthPath:
                    Set(ov, unit, index, current.Run.HealthPath, ParseString, v => current with { Run = current.Run with { HealthPath = v } });
                    return;
                case SpecOverrideFields.ReleaseCommand:
                    // A result from pipeline version 1 never looked; to the user that is "none declared".
                    Set(ov, unit, index,
                        current.Run.ReleaseCommand ?? DetectedValue<string>.NotApplicable("nothing in the repository declares a release command"),
                        ParseString, v => current with { Run = current.Run with { ReleaseCommand = v } });
                    return;
                default:
                    // A field added to SpecOverrideFields.All without a case here: say so rather than drop it.
                    Ask(field, unit, [ov.Value],
                        $"You chose '{ov.Value}' for '{field}' on '{unit}', which DeployAI cannot apply yet. It was not applied.");
                    return;
            }
        }

        private void NotDeployable(SpecOverride ov, string unit, string field)
        {
            if (!_units.Contains(unit))
            {
                Ask(field, unit, [ov.Value],
                    $"You chose '{ov.Value}' for '{unit}', which is no longer in the repository at this commit.");
                return;
            }

            // Present, not deployable, and the user said not to deploy it: the result already agrees.
            if (field == SpecOverrideFields.Deploy
                && string.Equals(ov.Value?.Trim(), SpecOverrideFields.DeployFalse, StringComparison.OrdinalIgnoreCase))
                return;

            Ask(field, unit, [ov.Value],
                $"You chose '{ov.Value}' for '{unit}', which is still in the repository at this commit but is no longer "
                + "detected as something to deploy.");
        }

        private void ApplyDeploy(SpecOverride ov, string unit, int index, DeployableUnit current)
        {
            // Compared against EvidenceFor, the same evidence the choice was fingerprinted against when
            // it was stored, so the two cannot drift.
            var proposed = DetectedValue<bool>.Defaulted(
                true, "detection proposed this unit as a deployable", EvidenceFor(current, SpecOverrideFields.Deploy).ToArray());
            var choice = OverrideApplication.Apply(proposed, ov, ParseDeploy);
            if (choice.Status != DetectionStatus.UserSet)
            {
                Ask(SpecOverrideFields.Deploy, unit, [SpecOverrideFields.DeployTrue, SpecOverrideFields.DeployFalse], choice.Reason!);
                return;
            }

            if (choice.Value)
            {
                Deployables[index] = current with { Confidence = 1 };
                Ambiguities.RemoveAll(a => a.Field == SpecOverrideFields.Deploy && Names(a, unit));
            }
            else
            {
                Deployables.RemoveAt(index);
                _notDeployed.Add(unit);
                Ambiguities.RemoveAll(a =>
                    string.Equals(PathKey(a.UnitPath), unit, StringComparison.Ordinal)
                    || (a.Field == SpecOverrideFields.Deploy && Names(a, unit)));
            }

            Applied.Add(ov);
        }

        private void ApplyRole(SpecOverride ov, string unit, int index, DeployableUnit current)
        {
            // Role carries no evidence of its own on a DeployableUnit, so EvidenceFor gives none and
            // OverrideApplication is used for its parse-failure handling. Read through EvidenceFor all
            // the same: it is what the choice was fingerprinted against when it was stored.
            var detected = DetectedValue<UnitRole>.Defaulted(
                current.Role, "the role detection assigned", EvidenceFor(current, SpecOverrideFields.Role).ToArray());
            var choice = OverrideApplication.Apply(detected, ov, ParseRole);
            if (choice.Status != DetectionStatus.UserSet)
            {
                Ask(SpecOverrideFields.Role, unit, [RoleText(current.Role)], choice.Reason!);
                return;
            }

            Deployables[index] = current with { Role = choice.Value, Confidence = 1 };
            Answered(SpecOverrideFields.Role, unit);
            Applied.Add(ov);
        }

        private void Set<T>(
            SpecOverride ov,
            string unit,
            int index,
            DetectedValue<T> detected,
            Func<string, T> parse,
            Func<DetectedValue<T>, DeployableUnit> replace)
        {
            var value = OverrideApplication.Apply(detected, ov, parse);
            Deployables[index] = replace(value);

            if (value.Status == DetectionStatus.UserSet)
            {
                Answered(ov.Field, unit);
                Applied.Add(ov);
                return;
            }

            // The stored value no longer parses: the field is Inconclusive and the user is asked again,
            // offered what detection found this time when it found anything.
            var candidates = detected.Status is DetectionStatus.Detected or DetectionStatus.Defaulted && detected.Value is not null
                ? [Convert.ToString(detected.Value, CultureInfo.InvariantCulture) ?? string.Empty]
                : Array.Empty<string>();
            Ask(ov.Field, unit, candidates, value.Reason!);
        }

        private void Answered(string field, string unit) =>
            Ambiguities.RemoveAll(a => a.Field == field && string.Equals(PathKey(a.UnitPath), unit, StringComparison.Ordinal));

        private void Ask(string field, string unit, IReadOnlyList<string> candidates, string reason) =>
            Added.Add(new Ambiguity(field, unit, candidates.ToArray(), reason));

        private static bool Names(Ambiguity a, string unit) =>
            string.Equals(PathKey(a.UnitPath), unit, StringComparison.Ordinal)
            || (a.Candidates ?? []).Any(c => string.Equals(PathKey(c), unit, StringComparison.Ordinal));
    }
}

/// <summary>What a deployable says about one <see cref="SpecOverrideFields"/> field.</summary>
/// <param name="Evidence">The facts the field rests on; empty for role and deploy.</param>
/// <param name="Status">How the value was reached; <c>null</c> for a field that is not a detected value.</param>
/// <param name="RepositoryChangedSinceChosen">
/// For a user-set detected value, whether its evidence moved since the choice; <c>null</c> for a field
/// that is not a detected value.
/// </param>
public sealed record DetectedFieldState(IReadOnlyList<Evidence> Evidence, DetectionStatus? Status, bool? RepositoryChangedSinceChosen);
