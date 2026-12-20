using System.Reflection;
using System.Text.RegularExpressions;
using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Infrastructure.ManagementPlatform;
using FluentAssertions;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Infrastructure;

public sealed class PostgresManagementPitxSubmissionAuthorizationRepositoryTests
{
    [Fact]
    public void AuditInsert_UsesOnlyCanonicalAuditEventColumns()
    {
        var repositorySource = ReadRepoFile(
            "src",
            "Services",
            "CentralPms",
            "src",
            "ExitPass.CentralPms.Infrastructure",
            "ManagementPlatform",
            "PostgresManagementPitxSubmissionAuthorizationRepository.cs");
        var canonicalDdl = ReadRepoFile("ExitPass_Full_Database_Creation_DDL_v1.2.sql");

        var table = Regex.Match(
            canonicalDdl,
            @"CREATE TABLE IF NOT EXISTS audit\.audit_events\s*\((?<body>.*?)\r?\n\);",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        table.Success.Should().BeTrue("the accepted DDL must expose the canonical audit table");
        var canonicalColumns = Regex.Matches(
                table.Groups["body"].Value,
                @"(?m)^\s+(?<name>[a-z_][a-z0-9_]*)\s+")
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);

        var insert = Regex.Match(
            repositorySource,
            @"INSERT INTO audit\.audit_events\s*\((?<body>.*?)\)\s*VALUES",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        insert.Success.Should().BeTrue("the report audit writer must retain an explicit column list");
        var insertedColumns = insert.Groups["body"].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        insertedColumns.Except(canonicalColumns, StringComparer.Ordinal).Should().BeEmpty();
        insertedColumns.Should().NotContain("site_id");
    }

    [Theory]
    [InlineData(false, false, "PitxSubmissionReport", null, null)]
    [InlineData(true, false, "Site", "site", null)]
    [InlineData(true, true, "Site", "site", "delivery")]
    public void AuditEntityMapping_PreservesCanonicalScopeAndRelatedReference(
        bool hasSite,
        bool hasDelivery,
        string expectedTargetType,
        string? expectedTargetId,
        string? expectedDeliveryReference)
    {
        var siteId = Guid.Parse("21000000-0000-4000-8000-000000000001");
        var deliveryId = Guid.Parse("21000000-0000-4000-8000-000000000002");
        var sessionId = Guid.Parse("21000000-0000-4000-8000-000000000003");
        var record = new ManagementPitxSubmissionAuditRecord(
            "PITX_SUBMISSION_REPORT_READ",
            "SUCCESS",
            "REPORT_RETURNED",
            Guid.Parse("21000000-0000-4000-8000-000000000004"),
            sessionId,
            hasSite ? siteId : null,
            hasDelivery ? deliveryId : null,
            Guid.Parse("21000000-0000-4000-8000-000000000005"),
            DateTimeOffset.Parse("2026-12-18T00:00:00Z"));

        var method = typeof(PostgresManagementPitxSubmissionAuthorizationRepository).GetMethod(
            "ResolveAuditEntityReferences",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        var mapping = method!.Invoke(null, [record]);
        mapping.Should().NotBeNull();

        ReadProperty<string>(mapping!, "TargetEntityType").Should().Be(expectedTargetType);
        ReadNullableGuidProperty(mapping!, "TargetEntityId").Should().Be(Resolve(expectedTargetId));
        ReadProperty<string>(mapping!, "RelatedEntityType").Should().Be("HumanSession");
        ReadProperty<Guid>(mapping!, "RelatedEntityId").Should().Be(sessionId);
        ReadNullableStringProperty(mapping!, "DetailsReference").Should().Be(
            expectedDeliveryReference is null ? null : $"pitx-submission-delivery:{deliveryId:D}");

        Guid? Resolve(string? reference) => reference switch
        {
            "site" => siteId,
            "delivery" => deliveryId,
            "session" => sessionId,
            null => null,
            _ => throw new InvalidOperationException($"Unsupported test reference {reference}.")
        };
    }

    private static T ReadProperty<T>(object instance, string propertyName) =>
        (T)(instance.GetType().GetProperty(propertyName)!.GetValue(instance)
            ?? throw new InvalidOperationException($"{propertyName} was null."));

    private static Guid? ReadNullableGuidProperty(object instance, string propertyName) =>
        (Guid?)instance.GetType().GetProperty(propertyName)!.GetValue(instance);

    private static string? ReadNullableStringProperty(object instance, string propertyName) =>
        (string?)instance.GetType().GetProperty(propertyName)!.GetValue(instance);

    private static string ReadRepoFile(params string[] pathParts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(pathParts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"{Path.Combine(pathParts)} was not found from the test output path.");
    }
}
