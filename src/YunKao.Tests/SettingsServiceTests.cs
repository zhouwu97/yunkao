using System.Text.Json;
using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public void Extraction_speed_defaults_to_fast_and_round_trips_without_changing_ai()
    {
        var folder = Directory.CreateTempSubdirectory("yunkao-speed-");
        try
        {
            var service = new SettingsService(folder.FullName, new InMemoryCredentialStore(), []);
            File.WriteAllText(service.SettingsPath, """{"ai_enabled":true}""");
            var settings = service.Load();
            Assert.Equal(ExtractionSpeed.Fast, settings.ExtractionSpeed);
            foreach (var speed in new[] { ExtractionSpeed.Standard, ExtractionSpeed.Slow, ExtractionSpeed.Fast })
            {
                settings.ExtractionSpeed = speed;
                service.Save(settings);
                settings = service.Load();
                Assert.Equal(speed, settings.ExtractionSpeed);
                Assert.True(settings.AiEnabled);
            }
            File.WriteAllText(service.SettingsPath, """{"extraction_speed":999}""");
            Assert.Equal(ExtractionSpeed.Fast, service.Load().ExtractionSpeed);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Switching_automatic_answers_preserves_manual_configuration()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-ai-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new SettingsService(root, new InMemoryCredentialStore(), []);
            var settings = service.Load();
            Assert.False(settings.AiEnabled);
            settings.AiModel = "test-model";
            service.Save(settings, aiKey: "test-key");
            foreach (var enabled in new[] { true, false })
            {
                settings = service.Load();
                settings.AiEnabled = enabled;
                service.Save(settings);
                Assert.Equal(enabled, service.Load().AiEnabled);
                var config = service.LoadAiConfiguration();
                Assert.Equal("test-model", config.Model);
                Assert.Equal("test-key", config.ApiKey);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("DOCX", "DOCX")]
    [InlineData(" txt ", "TXT")]
    [InlineData("Markdown", "MD")]
    [InlineData(".md", "MD")]
    [InlineData("unsupported", "PDF")]
    [InlineData("", "PDF")]
    public void Loads_legacy_export_format_and_preserves_it_after_saving(string storedFormat, string expected)
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-format-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "settings.json"),
                JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["schema_version"] = SettingsService.CurrentSchemaVersion,
                    ["default_export_format"] = storedFormat,
                }));
            var service = new SettingsService(root, new InMemoryCredentialStore());
            AppSettings settings = service.Load();
            Assert.Equal(expected, settings.DefaultExportFormat);
            service.Save(settings);
            Assert.Equal(expected, service.Load().DefaultExportFormat);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Migrates_legacy_ai_key_to_credential_store_without_writing_it_to_json()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string legacy = Path.Combine(root, "config.json");
            File.WriteAllText(legacy, "{\"ai_provider\":\"custom\",\"ai_api_key\":\"secret-key\",\"yunkao_user\":\"20260001\",\"yunkao_password\":\"local-password\"}");

            var credentials = new InMemoryCredentialStore();
            var service = new SettingsService(root, credentials, [legacy]);
            AppSettings settings = service.Load();

            Assert.Equal("20260001", settings.YunKaoUser);
            Assert.Equal("secret-key", credentials.Get(SettingsService.AiCredentialService, "custom"));
            Assert.Equal("local-password", credentials.Get(SettingsService.YunKaoCredentialService, "u101441_20260001"));

            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "settings.json")));
            Assert.False(json.RootElement.TryGetProperty("ai_api_key", out _));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Backs_up_corrupt_settings_before_recreating_defaults()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            File.WriteAllText(settingsPath, "{ this is not json");

            var service = new SettingsService(root, new InMemoryCredentialStore());
            service.Load();

            Assert.NotEmpty(Directory.GetFiles(root, "settings.corrupt-*.json"));
            Assert.DoesNotContain("this is not json", File.ReadAllText(settingsPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Persists_supported_appearance_settings()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-appearance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new SettingsService(root, new InMemoryCredentialStore());
            var settings = service.Load();
            settings.AppearanceMaterial = "mica";
            settings.AppearanceClarity = "transparent";

            service.Save(settings);
            AppSettings reloaded = service.Load();

            Assert.Equal("mica", reloaded.AppearanceMaterial);
            Assert.Equal("transparent", reloaded.AppearanceClarity);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(6, 6)]
    [InlineData(99, 10)]
    public void Ai_concurrency_round_trips_within_limits(int stored, int expected)
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-concurrency-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new SettingsService(root, new InMemoryCredentialStore(), []);
            var settings = service.Load();
            Assert.Equal(3, settings.AiConcurrency);
            settings.AiConcurrency = stored;
            service.Save(settings);
            Assert.Equal(expected, service.Load().AiConcurrency);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Queue_keeps_last_usable_ai_until_the_new_provider_is_ready()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-switch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new SettingsService(root, new InMemoryCredentialStore(), []);
            var settings = service.Load();
            service.Save(settings, aiKey: "old-key");
            Assert.Equal("old-key", service.LoadAiConfigurationForQueue().ApiKey);

            settings.AiProvider = "deepseek";
            settings.AiBaseUrl = "https://api.deepseek.com";
            settings.AiModel = "deepseek-v4-flash";
            service.Save(settings);
            Assert.Equal("openai", service.LoadAiConfigurationForQueue().Provider);

            service.SetAiKey("openai", "");
            Assert.False(service.LoadAiConfigurationForQueue().IsComplete);

            service.Save(settings, aiKey: "new-key");
            Assert.Equal("deepseek", service.LoadAiConfigurationForQueue().Provider);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Normalizes_invalid_appearance_settings_to_safe_defaults()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-appearance-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                "{\"appearance_material\":\"unknown\",\"appearance_clarity\":null}");

            var service = new SettingsService(root, new InMemoryCredentialStore());
            AppSettings settings = service.Load();

            Assert.Equal("acrylic", settings.AppearanceMaterial);
            Assert.Equal("standard", settings.AppearanceClarity);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Research_settings_keep_the_search_key_out_of_the_settings_file()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-settings-research-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new SettingsService(root, new InMemoryCredentialStore());
            Assert.Equal(ResearchMode.Materials, service.LoadResearchSettings().Mode);
            AppSettings settings = service.Load();
            settings.AiResearch = "web";
            service.Save(settings);
            Assert.Equal(ResearchMode.Materials, service.LoadResearchSettings().Effective);
            service.SetSearchKey(" tvly-secret ");
            Assert.Equal(new ResearchSettings(ResearchMode.Web, "tvly-secret"), service.LoadResearchSettings());
            Assert.DoesNotContain("tvly-secret", File.ReadAllText(service.SettingsPath));
            settings.AiResearch = "unknown";
            service.Save(settings);
            Assert.Equal("materials", service.Load().AiResearch);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
