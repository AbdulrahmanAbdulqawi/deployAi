namespace DeployAI.Core.AppSpec;

/// <summary>
/// One problem <see cref="AppSpecValidator"/> found. <paramref name="Service"/> and
/// <paramref name="Key"/> name where (either may be null); <paramref name="Message"/> is plain words
/// a non-technical user can read.
/// </summary>
public sealed record AppSpecError(string Code, string? Service, string? Key, string Message);

/// <summary>The stable codes of <see cref="AppSpecError"/>.</summary>
public static class AppSpecErrorCodes
{
    public const string InvalidName = "invalid_name";
    public const string DuplicateName = "duplicate_name";
    public const string MalformedReference = "malformed_reference";
    public const string EmptyReference = "empty_reference";
    public const string UnknownReference = "unknown_reference";
    public const string UnknownField = "unknown_field";
    public const string NoPublicAddress = "no_public_address";
    public const string NoPrivateAddress = "no_private_address";
    public const string MissingCronSchedule = "missing_cron_schedule";
}

/// <summary>Checks an <see cref="AppSpec"/> against the rules of doc 14 §2.2 before anything is planned from it.</summary>
public static class AppSpecValidator
{
    /// <summary>
    /// Returns every problem in <paramref name="spec"/>; an empty list means it is valid. Only
    /// <see cref="ValueSource.Reference"/> bindings are read for <c>${{...}}</c> tokens: a literal or a
    /// secret may contain that text and mean it. A service may reference its own address (a
    /// same-origin proxy app needs its own URL), but its kind still has to have that address.
    /// </summary>
    public static IReadOnlyList<AppSpecError> Validate(AppSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var errors = new List<AppSpecError>();

        ValidateNames(spec, errors);

        var services = new Dictionary<string, ServiceSpec>(StringComparer.Ordinal);
        foreach (var service in spec.Services)
        {
            services.TryAdd(service.Name ?? string.Empty, service);
        }

        var datastores = new Dictionary<string, DatastoreSpec>(StringComparer.Ordinal);
        foreach (var datastore in spec.Datastores)
        {
            datastores.TryAdd(datastore.Name ?? string.Empty, datastore);
        }

        foreach (var service in spec.Services)
        {
            if (service.Kind == ServiceKind.Cron && string.IsNullOrWhiteSpace(service.CronSchedule))
            {
                errors.Add(new AppSpecError(
                    AppSpecErrorCodes.MissingCronSchedule,
                    service.Name,
                    null,
                    $"{service.Name} is a scheduled job, but no schedule says when it should run."));
            }

            foreach (var binding in service.Env ?? [])
            {
                if (binding.Source == ValueSource.Reference)
                {
                    ValidateReferences(service, binding, services, datastores, errors);
                }
            }
        }

        return errors;
    }

    private static void ValidateNames(AppSpec spec, List<AppSpecError> errors)
    {
        var names = spec.Services.Select(s => (s.Name, IsService: true))
            .Concat(spec.Datastores.Select(d => (d.Name, IsService: false)));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reportedDuplicates = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (name, isService) in names)
        {
            var what = isService ? "service" : "database";
            if (!EnvReference.IsValidName(name))
            {
                errors.Add(new AppSpecError(
                    AppSpecErrorCodes.InvalidName,
                    name,
                    null,
                    $"The {what} name \"{name}\" can only use lowercase letters, digits and hyphens, must not start "
                    + "with a hyphen, and can be at most 63 characters long."));
            }

            if (!seen.Add(name ?? string.Empty) && reportedDuplicates.Add(name ?? string.Empty))
            {
                errors.Add(new AppSpecError(
                    AppSpecErrorCodes.DuplicateName,
                    name,
                    null,
                    $"Two parts of this app are both called \"{name}\"; services and databases each need their own name."));
            }
        }
    }

    private static void ValidateReferences(
        ServiceSpec service,
        EnvBinding binding,
        IReadOnlyDictionary<string, ServiceSpec> services,
        IReadOnlyDictionary<string, DatastoreSpec> datastores,
        List<AppSpecError> errors)
    {
        var parsed = EnvReference.Parse(binding.Value);
        foreach (var error in parsed.Errors)
        {
            errors.Add(new AppSpecError(
                AppSpecErrorCodes.MalformedReference,
                service.Name,
                binding.Key,
                $"{binding.Key} on {service.Name} contains \"{error.Text}\". {error.Message}"));
        }

        if (parsed.Tokens.Count == 0 && parsed.Errors.Count == 0)
        {
            errors.Add(new AppSpecError(
                AppSpecErrorCodes.EmptyReference,
                service.Name,
                binding.Key,
                $"{binding.Key} on {service.Name} is meant to point at another part of the app, but it names none."));
        }

        foreach (var token in parsed.Tokens)
        {
            var error = CheckToken(service, binding, token, services, datastores);
            if (error is not null)
            {
                errors.Add(error);
            }
        }
    }

    private static AppSpecError? CheckToken(
        ServiceSpec service,
        EnvBinding binding,
        EnvReferenceToken token,
        IReadOnlyDictionary<string, ServiceSpec> services,
        IReadOnlyDictionary<string, DatastoreSpec> datastores)
    {
        AppSpecError Error(string code, string message) => new(code, service.Name, binding.Key, message);

        if (services.TryGetValue(token.Name, out var target))
        {
            var kind = ServiceKindValues.ToValue(target.Kind);
            if (!ReferenceFields.ServiceFields.Contains(token.Field))
            {
                return Error(
                    AppSpecErrorCodes.UnknownField,
                    $"{binding.Key} on {service.Name} asks for {token.Field} of {token.Name}, but a service only has "
                    + string.Join(", ", ReferenceFields.ServiceFields.Order(StringComparer.Ordinal)) + ".");
            }

            if (token.Field is ReferenceFields.PublicUrl or ReferenceFields.PublicOrigins
                && !ServiceKindValues.HasPublicDomain(target.Kind))
            {
                return Error(
                    AppSpecErrorCodes.NoPublicAddress,
                    $"{binding.Key} on {service.Name} asks for the public address of {token.Name}, "
                    + $"but {token.Name} is {kind}, so it has no public address.");
            }

            if (token.Field is ReferenceFields.PrivateUrl or ReferenceFields.PrivateHost or ReferenceFields.Port
                && ServiceKindValues.ListensOnNothing(target.Kind))
            {
                return Error(
                    AppSpecErrorCodes.NoPrivateAddress,
                    $"{binding.Key} on {service.Name} asks for {token.Field} of {token.Name}, "
                    + $"but {token.Name} is a {kind} and listens on nothing, so there is no address to reach it at.");
            }

            return null;
        }

        if (datastores.ContainsKey(token.Name))
        {
            return ReferenceFields.DatastoreFields.Contains(token.Field)
                ? null
                : Error(
                    AppSpecErrorCodes.UnknownField,
                    $"{binding.Key} on {service.Name} asks for {token.Field} of the database {token.Name}, but a database only has "
                    + string.Join(", ", ReferenceFields.DatastoreFields.Order(StringComparer.Ordinal)) + ".");
        }

        return Error(
            AppSpecErrorCodes.UnknownReference,
            $"{binding.Key} on {service.Name} points at {token.Name}, but this app has no service or database called {token.Name}.");
    }
}
