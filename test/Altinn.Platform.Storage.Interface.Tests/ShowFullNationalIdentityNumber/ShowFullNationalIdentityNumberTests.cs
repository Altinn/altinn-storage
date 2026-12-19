using System;
using Altinn.Platform.Storage.Interface.Models;
using Newtonsoft.Json;
using Xunit;
using TextJson = System.Text.Json;

namespace Altinn.Platform.Storage.Interface.Tests.ShowFullNationalIdentityNumber;

/// <summary>
/// Pins the wire contract of <see cref="Application.ShowFullNationalIdentityNumber"/>. Apps read it with camelCase
/// System.Text.Json, the API with Newtonsoft, and Storage persists the model with default System.Text.Json options. A
/// missing value must stay missing through all of them, so that tools rewriting the metadata don't turn "not chosen"
/// into an explicit choice.
/// </summary>
public class ShowFullNationalIdentityNumberTests
{
    private const string WireName = "showFullNationalIdentityNumber";

    private static readonly TextJson.JsonSerializerOptions _camelCase = new()
    {
        PropertyNamingPolicy = TextJson.JsonNamingPolicy.CamelCase,
    };

    private static readonly TextJson.JsonSerializerOptions _persisted = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MetadataWithTheSetting_IsReadByBothSerializers(bool value)
    {
        string json = $$"""{"id":"ttd/app","{{WireName}}":{{(value ? "true" : "false")}}}""";

        Assert.Equal(value, ReadNewtonsoft(json).ShowFullNationalIdentityNumber);
        Assert.Equal(value, ReadTextJson(json, _camelCase).ShowFullNationalIdentityNumber);
    }

    [Fact]
    public void MetadataWithoutTheSetting_IsNull()
    {
        const string json = """{"id":"ttd/app"}""";

        Assert.Null(ReadNewtonsoft(json).ShowFullNationalIdentityNumber);
        Assert.Null(ReadTextJson(json, _camelCase).ShowFullNationalIdentityNumber);
    }

    [Fact]
    public void UnsetSetting_IsNotWritten()
    {
        Application application = new() { Id = "ttd/app" };

        Assert.DoesNotContain(WireName, JsonConvert.SerializeObject(application));
        Assert.DoesNotContain(WireName, TextJson.JsonSerializer.Serialize(application, _camelCase));
        Assert.DoesNotContain(
            WireName,
            TextJson.JsonSerializer.Serialize(application, _persisted),
            StringComparison.OrdinalIgnoreCase
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SetSetting_RoundTripsThroughEverySerializer(bool value)
    {
        Application application = new() { Id = "ttd/app", ShowFullNationalIdentityNumber = value };

        string newtonsoftJson = JsonConvert.SerializeObject(application);
        string camelCaseJson = TextJson.JsonSerializer.Serialize(application, _camelCase);
        string persistedJson = TextJson.JsonSerializer.Serialize(application, _persisted);

        Assert.Contains($"\"{WireName}\":{(value ? "true" : "false")}", newtonsoftJson);
        // Storage persists with default System.Text.Json options, so the key in the database is the property name
        Assert.Contains(
            $"\"{nameof(Application.ShowFullNationalIdentityNumber)}\":{(value ? "true" : "false")}",
            persistedJson
        );
        Assert.Equal(value, ReadNewtonsoft(newtonsoftJson).ShowFullNationalIdentityNumber);
        Assert.Equal(value, ReadTextJson(camelCaseJson, _camelCase).ShowFullNationalIdentityNumber);
        Assert.Equal(value, ReadTextJson(persistedJson, _persisted).ShowFullNationalIdentityNumber);
    }

    private static Application ReadNewtonsoft(string json) =>
        JsonConvert.DeserializeObject<Application>(json)
        ?? throw new InvalidOperationException("Newtonsoft read no application");

    private static Application ReadTextJson(string json, TextJson.JsonSerializerOptions options) =>
        TextJson.JsonSerializer.Deserialize<Application>(json, options)
        ?? throw new InvalidOperationException("System.Text.Json read no application");
}
