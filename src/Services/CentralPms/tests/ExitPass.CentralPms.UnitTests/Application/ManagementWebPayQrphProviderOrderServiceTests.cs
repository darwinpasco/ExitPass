using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Application.Security;
using ExitPass.CentralPms.Api.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

public sealed class ManagementWebPayQrphProviderOrderServiceTests
{
    private readonly IManagementConfigurationRepository _repository = Substitute.For<IManagementConfigurationRepository>();

    [Theory]
    [InlineData("PAYMONGO", "AUB")]
    [InlineData("AUB", "PAYMONGO")]
    public async Task UpdateAsync_AcceptsOnlyTheTwoApprovedProviderOrders(
        string primary,
        string secondary)
    {
        var actor = Guid.NewGuid();
        var expected = ProviderOrder(primary, secondary, 2, actor);
        _repository.UpdateWebPayQrphProviderOrderAsync(primary, secondary, 1, actor, Arg.Any<CancellationToken>())
            .Returns(expected);
        var service = new ManagementConfigurationService(_repository, Substitute.For<ExitPass.CentralPms.Application.VendorParking.IContinuityTariffCalculator>());

        var result = await service.UpdateWebPayQrphProviderOrderAsync(
            new ManagementWebPayQrphProviderOrderUpdate(primary.ToLowerInvariant(), secondary.ToLowerInvariant(), 1),
            actor,
            CancellationToken.None);

        result.Should().Be(expected);
        await _repository.Received(1).UpdateWebPayQrphProviderOrderAsync(
            primary,
            secondary,
            1,
            actor,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("PAYMONGO", "PAYMONGO")]
    [InlineData("AUB", "AUB")]
    [InlineData("OTHER", "PAYMONGO")]
    [InlineData("PAYMONGO", "OTHER")]
    public async Task UpdateAsync_RejectsAnUnapprovedOrDuplicateProviderPair(
        string primary,
        string secondary)
    {
        var service = new ManagementConfigurationService(_repository, Substitute.For<ExitPass.CentralPms.Application.VendorParking.IContinuityTariffCalculator>());

        var action = () => service.UpdateWebPayQrphProviderOrderAsync(
            new ManagementWebPayQrphProviderOrderUpdate(primary, secondary, 1),
            Guid.NewGuid(),
            CancellationToken.None);

        await action.Should().ThrowAsync<ManagementConfigurationException>()
            .Where(exception => exception.ErrorCode == "WEBPAY_QRPH_PROVIDER_ORDER_INVALID");
        await _repository.DidNotReceiveWithAnyArgs().UpdateWebPayQrphProviderOrderAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task UpdateAsync_RejectsMissingOptimisticConcurrencyVersionBeforePersistence()
    {
        var service = new ManagementConfigurationService(_repository, Substitute.For<ExitPass.CentralPms.Application.VendorParking.IContinuityTariffCalculator>());

        var action = () => service.UpdateWebPayQrphProviderOrderAsync(
            new ManagementWebPayQrphProviderOrderUpdate("PAYMONGO", "AUB", 0),
            Guid.NewGuid(),
            CancellationToken.None);

        await action.Should().ThrowAsync<ManagementConfigurationException>()
            .Where(exception => exception.ErrorCode == "WEBPAY_QRPH_PROVIDER_ORDER_INVALID");
        await _repository.DidNotReceiveWithAnyArgs().UpdateWebPayQrphProviderOrderAsync(default!, default!, default, default, default);
    }

    [Fact]
    public void PolicyCatalog_UsesExistingPlatformConfigurationAdministratorPermissions()
    {
        ExitPass.CentralPms.Application.Security.CentralPmsRbacPolicyCatalog
            .ResolvePermissions("ManagementPlatformConfigRead")
            .Should().Equal("platform-config.view");
        ExitPass.CentralPms.Application.Security.CentralPmsRbacPolicyCatalog
            .ResolvePermissions("ManagementPlatformConfigManage")
            .Should().Equal("platform-config.manage");
    }

    [Fact]
    public async Task ManagementPlatformConfigManage_WithAdministratorPermission_AllowsDirectApiCall()
    {
        var nextCalled = false;
        var middleware = new CentralPmsRbacMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = ConfigurationContext("platform-config.manage");

        await InvokeRbacAsync(middleware, context);

        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("platform-config.view")]
    [InlineData("payment.view")]
    [InlineData("")]
    public async Task ManagementPlatformConfigManage_WithoutAdministratorPermission_DeniesDirectApiCall(
        string permission)
    {
        var nextCalled = false;
        var middleware = new CentralPmsRbacMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = ConfigurationContext(permission);

        await InvokeRbacAsync(middleware, context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private static ManagementWebPayQrphProviderOrder ProviderOrder(
        string primary,
        string secondary,
        long rowVersion,
        Guid? actor) =>
        new(
            "WEBPAY_QRPH",
            "WEBPAY",
            "QRPH",
            "PHP",
            primary,
            secondary,
            rowVersion,
            DateTimeOffset.UtcNow,
            actor);

    private static DefaultHttpContext ConfigurationContext(string permission)
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new ReconciliationPolicyMetadata("ManagementPlatformConfigManage")),
            "update-webpay-qrph-provider-order"));
        context.Request.Headers[CentralPmsRbacPolicyCatalog.UserIdHeaderName] = Guid.NewGuid().ToString("D");
        context.Request.Headers[CentralPmsRbacPolicyCatalog.PermissionsHeaderName] = permission;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Task InvokeRbacAsync(CentralPmsRbacMiddleware middleware, DefaultHttpContext context)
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
