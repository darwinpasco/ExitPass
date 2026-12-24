using ExitPass.CentralPms.Api.Security;
using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Application.Security;
using ExitPass.CentralPms.Contracts.ManagementPlatform;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

public sealed class ManagementPitxSubmissionReportingApiContractTests
{
    [Fact]
    public void PolicyCatalog_MapsOnlyTheDedicatedReportPermission()
    {
        CentralPmsRbacPolicyCatalog.ResolvePermissions(ManagementPitxSubmissionReportingValues.Policy)
            .Should().Equal(ManagementPitxSubmissionReportingValues.Permission);
    }

    [Fact]
    public void BrowserContracts_ContainNoActorCredentialOrMiddlewareAuthorityFields()
    {
        var names = new[]
        {
            typeof(ManagementPitxSubmissionSitesResponse),
            typeof(ManagementPitxSubmissionReportResponse),
            typeof(ManagementPitxSubmissionRowDto),
            typeof(ManagementPitxSubmissionHistoryDto)
        }.SelectMany(type => type.GetProperties()).Select(property => property.Name).ToArray();

        names.Should().NotContain(name => name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("ServiceIdentity", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("Actor", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("Permission", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("StorePath", StringComparison.OrdinalIgnoreCase));
        names.Should().NotContain(name => name.Contains("Raw", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BrowserRowContract_CarriesSubmittedValuesSeparatelyFromSourcePayable()
    {
        typeof(ManagementPitxSubmissionRow).GetProperty("SubmittedValues").Should().NotBeNull();
        var property = typeof(ManagementPitxSubmissionRowDto).GetProperty("SubmittedValues");
        property.Should().NotBeNull();
        property!.PropertyType.Should().Be(typeof(IReadOnlyList<ManagementPitxSubmissionAmountDto>));
    }

    [Fact]
    public void BrowserRowAndHistoryContracts_CarryTypedSourceFactsAndComparisonsSeparately()
    {
        typeof(ManagementPitxSubmissionRow).GetProperty("SourceFacts").Should().NotBeNull();
        typeof(ManagementPitxSubmissionRow).GetProperty("FinancialComparisons").Should().NotBeNull();
        typeof(ManagementPitxSubmissionHistory).GetProperty("SourceFacts").Should().NotBeNull();
        typeof(ManagementPitxSubmissionHistory).GetProperty("FinancialComparisons").Should().NotBeNull();

        typeof(ManagementPitxSubmissionRowDto).GetProperty("SourceFacts")!.PropertyType
            .Should().Be(typeof(ManagementPitxSubmissionSourceFactsDto));
        typeof(ManagementPitxSubmissionRowDto).GetProperty("FinancialComparisons")!.PropertyType
            .Should().Be(typeof(IReadOnlyList<ManagementPitxSubmissionFinancialComparisonDto>));
        typeof(ManagementPitxSubmissionHistoryDto).GetProperty("SourceFacts")!.PropertyType
            .Should().Be(typeof(ManagementPitxSubmissionSourceFactsDto));
        typeof(ManagementPitxSubmissionHistoryDto).GetProperty("FinancialComparisons")!.PropertyType
            .Should().Be(typeof(IReadOnlyList<ManagementPitxSubmissionFinancialComparisonDto>));
    }

    [Fact]
    public async Task DirectApiCall_WithDedicatedPermission_CanReachEndpoint()
    {
        var nextCalled = false;
        var middleware = new CentralPmsRbacMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = Context(ManagementPitxSubmissionReportingValues.Permission);

        await InvokeAsync(middleware, context);

        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("reports.view")]
    [InlineData("reconciliation.view")]
    [InlineData("sales-invoice-report.view")]
    public async Task DirectApiCall_WithoutDedicatedPermission_IsDeniedBeforeEndpoint(string permission)
    {
        var nextCalled = false;
        var middleware = new CentralPmsRbacMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = Context(permission);

        await InvokeAsync(middleware, context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private static DefaultHttpContext Context(string permission)
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new ReconciliationPolicyMetadata(ManagementPitxSubmissionReportingValues.Policy)),
            "read-pitx-submission-report"));
        context.Request.Headers[CentralPmsRbacPolicyCatalog.UserIdHeaderName] = Guid.NewGuid().ToString("D");
        context.Request.Headers[CentralPmsRbacPolicyCatalog.PermissionsHeaderName] = permission;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Task InvokeAsync(CentralPmsRbacMiddleware middleware, DefaultHttpContext context)
    {
        var environment = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        return middleware.InvokeAsync(
            context,
            Options.Create(new CentralPmsRbacOptions
            {
                Enabled = true,
                AllowPermissionHeader = true,
                AllowFixtureIdentityHeaders = true
            }),
            Substitute.For<ICentralPmsRbacRepository>(),
            environment,
            NullLogger<CentralPmsRbacMiddleware>.Instance);
    }
}
