using DeployAI.Core.AppSpec;
using Xunit;
using Spec = DeployAI.Core.AppSpec.AppSpec;

namespace DeployAI.Tests.AppSpec;

public class AppSpecValidatorTests
{
    internal static EnvBinding Ref(string key, string value) =>
        new(key, ValueSource.Reference, value, BuildTime: false, Secret: false, Why: "test");

    internal static ServiceSpec Service(string name, ServiceKind kind, params EnvBinding[] env) =>
        new(name, kind, UnitPath: name, Env: env, CronSchedule: kind == ServiceKind.Cron ? "0 * * * *" : null);

    internal static Spec SpecOf(IEnumerable<ServiceSpec> services, params DatastoreSpec[] datastores) =>
        new("production", EnvironmentKind.Production, services.ToList(), datastores);

    /// <summary>The normal split-origin shape: the website calls the API, the API allows the website's origin.</summary>
    internal static Spec SplitOrigin() => SpecOf(
        [
            Service("web", ServiceKind.Static, Ref("VITE_API_URL", "${{api.PUBLIC_URL}}/v1")),
            Service("api", ServiceKind.Web,
                Ref("CORS_ORIGINS", "${{web.PUBLIC_ORIGINS}}"),
                Ref("ConnectionStrings__Default", "${{db.CONNECTION_STRING}}")),
        ],
        new DatastoreSpec("db", DatastoreEngine.Postgres));

    private static AppSpecError Only(Spec spec, string code)
    {
        var errors = AppSpecValidator.Validate(spec);
        var error = Assert.Single(errors);
        Assert.Equal(code, error.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        return error;
    }

    [Fact]
    public void ValidSplitOriginSpec_HasNoErrors()
    {
        Assert.Empty(AppSpecValidator.Validate(SplitOrigin()));
    }

    [Fact]
    public void EmptySpec_HasNoErrors()
    {
        Assert.Empty(AppSpecValidator.Validate(SpecOf([])));
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("-api")]
    [InlineData("api_v2")]
    [InlineData("")]
    public void InvalidServiceName_IsReported(string name)
    {
        var error = Only(SpecOf([Service(name, ServiceKind.Web)]), AppSpecErrorCodes.InvalidName);
        Assert.Equal(name, error.Service);
    }

    [Fact]
    public void InvalidDatastoreName_IsReported()
    {
        Only(SpecOf([], new DatastoreSpec("My_DB", DatastoreEngine.Postgres)), AppSpecErrorCodes.InvalidName);
    }

    [Fact]
    public void DuplicateServiceName_IsReported()
    {
        var error = Only(
            SpecOf([Service("api", ServiceKind.Web), Service("api", ServiceKind.Private)]),
            AppSpecErrorCodes.DuplicateName);
        Assert.Equal("api", error.Service);
    }

    [Fact]
    public void ServiceAndDatastoreShareOneNamespace()
    {
        Only(
            SpecOf([Service("db", ServiceKind.Web)], new DatastoreSpec("db", DatastoreEngine.Postgres)),
            AppSpecErrorCodes.DuplicateName);
    }

    [Fact]
    public void ReferenceToUnknownName_IsReported()
    {
        var error = Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("API_URL", "${{backend.PUBLIC_URL}}"))]),
            AppSpecErrorCodes.UnknownReference);
        Assert.Equal("web", error.Service);
        Assert.Equal("API_URL", error.Key);
        Assert.Contains("backend", error.Message);
    }

    [Fact]
    public void DatastoreFieldOnService_IsUnknownField()
    {
        Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("X", "${{api.DATABASE_URL}}")), Service("api", ServiceKind.Web)]),
            AppSpecErrorCodes.UnknownField);
    }

    [Fact]
    public void ServiceFieldOnDatastore_IsUnknownField()
    {
        Only(
            SpecOf([Service("api", ServiceKind.Web, Ref("X", "${{db.PUBLIC_URL}}"))], new DatastoreSpec("db", DatastoreEngine.Postgres)),
            AppSpecErrorCodes.UnknownField);
    }

    [Fact]
    public void MadeUpField_IsUnknownField()
    {
        Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("X", "${{api.SOMETHING}}")), Service("api", ServiceKind.Web)]),
            AppSpecErrorCodes.UnknownField);
    }

    [Theory]
    [InlineData(ServiceKind.Private, "PUBLIC_URL")]
    [InlineData(ServiceKind.Private, "PUBLIC_ORIGINS")]
    [InlineData(ServiceKind.Worker, "PUBLIC_URL")]
    [InlineData(ServiceKind.Cron, "PUBLIC_ORIGINS")]
    public void PublicFieldOfServiceWithoutPublicDomain_IsReported(ServiceKind kind, string field)
    {
        var error = Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("API_URL", "${{api." + field + "}}")), Service("api", kind)]),
            AppSpecErrorCodes.NoPublicAddress);
        Assert.Contains("api is " + ServiceKindValues.ToValue(kind), error.Message);
        Assert.Contains("no public address", error.Message);
    }

    [Theory]
    [InlineData(ServiceKind.Worker, "PRIVATE_URL")]
    [InlineData(ServiceKind.Cron, "PRIVATE_URL")]
    [InlineData(ServiceKind.Worker, "PRIVATE_HOST")]
    [InlineData(ServiceKind.Cron, "PRIVATE_HOST")]
    [InlineData(ServiceKind.Worker, "PORT")]
    [InlineData(ServiceKind.Cron, "PORT")]
    public void PrivateAddressOfServiceThatListensOnNothing_IsReported(ServiceKind kind, string field)
    {
        Only(
            SpecOf([Service("api", ServiceKind.Web, Ref("JOBS_ADDR", "${{jobs." + field + "}}")), Service("jobs", kind)]),
            AppSpecErrorCodes.NoPrivateAddress);
    }

    [Fact]
    public void ServiceWithNullEnv_IsValidatedWithoutThrowing()
    {
        var spec = SpecOf([new ServiceSpec("api", ServiceKind.Web, null, null!)]);

        Assert.Empty(AppSpecValidator.Validate(spec));
    }

    [Fact]
    public void PrivateUrlOfPrivateService_IsAllowed()
    {
        Assert.Empty(AppSpecValidator.Validate(
            SpecOf([Service("api", ServiceKind.Web, Ref("AUTH_URL", "${{auth.PRIVATE_URL}}")), Service("auth", ServiceKind.Private)])));
    }

    [Fact]
    public void CronWithoutSchedule_IsReported()
    {
        var cron = new ServiceSpec("nightly", ServiceKind.Cron, "jobs", [], CronSchedule: "  ");

        var error = Only(SpecOf([cron]), AppSpecErrorCodes.MissingCronSchedule);
        Assert.Equal("nightly", error.Service);
    }

    [Theory]
    [InlineData("PUBLIC_URL")]
    [InlineData("PUBLIC_ORIGINS")]
    [InlineData("PRIVATE_URL")]
    [InlineData("PRIVATE_HOST")]
    public void ServiceReferencingItsOwnAddress_IsAllowed(string field)
    {
        Assert.Empty(AppSpecValidator.Validate(
            SpecOf([Service("app", ServiceKind.Web, Ref("SELF", "${{app." + field + "}}"))])));
    }

    [Fact]
    public void MalformedReference_IsReported()
    {
        var error = Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("API_URL", "${{api.}}")), Service("api", ServiceKind.Web)]),
            AppSpecErrorCodes.MalformedReference);
        Assert.Equal("API_URL", error.Key);
    }

    [Fact]
    public void ReferenceBindingWithNoToken_IsReported()
    {
        Only(
            SpecOf([Service("web", ServiceKind.Static, Ref("API_URL", "https://example.com"))]),
            AppSpecErrorCodes.EmptyReference);
    }

    [Fact]
    public void LiteralBinding_IsNotParsedForReferences()
    {
        var literal = new EnvBinding("TEMPLATE", ValueSource.Literal, "${{whatever.}}", false, false, "test");

        Assert.Empty(AppSpecValidator.Validate(SpecOf([Service("api", ServiceKind.Web, literal)])));
    }
}
