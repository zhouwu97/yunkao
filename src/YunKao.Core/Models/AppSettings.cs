using System.Text.Json.Serialization;

namespace YunKao.Core.Models;

public enum ExtractionSpeed
{
    Fast = 0,
    Standard = 1,
    Slow = 2,
}

public sealed class AppSettings
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("yunkao_user")]
    public string YunKaoUser { get; set; } = "";

    [JsonPropertyName("yunkao_remember_password")]
    public bool RememberYunKaoPassword { get; set; } = true;

    [JsonPropertyName("default_export_dir")]
    public string DefaultExportDirectory { get; set; } = "";

    [JsonPropertyName("export_prefix")]
    public string ExportPrefix { get; set; } = "基础题库导出";

    [JsonPropertyName("default_export_format")]
    public string DefaultExportFormat { get; set; } = "PDF";

    [JsonPropertyName("auto_open_after_export")]
    public bool AutoOpenAfterExport { get; set; } = true;

    [JsonPropertyName("export_without_answers")]
    public bool ExportWithoutAnswers { get; set; }

    [JsonPropertyName("extraction_speed")]
    public ExtractionSpeed ExtractionSpeed { get; set; } = ExtractionSpeed.Fast;

    [JsonPropertyName("ai_enabled")]
    public bool AiEnabled { get; set; }

    [JsonPropertyName("ai_provider")]
    public string AiProvider { get; set; } = "openai";

    [JsonPropertyName("ai_base_url")]
    public string AiBaseUrl { get; set; } = "https://api.openai.com/v1";

    [JsonPropertyName("ai_model")]
    public string AiModel { get; set; } = "gpt-4o-mini";

    [JsonPropertyName("ai_supports_images")]
    public bool AiSupportsImages { get; set; } = true;

    [JsonPropertyName("ai_concurrency")]
    public int AiConcurrency { get; set; } = 3;

    /// <summary>补答时查阅资料：off 不查，materials 教材课件，web 教材课件和网页。</summary>
    [JsonPropertyName("ai_research")]
    public string AiResearch { get; set; } = "materials";

    [JsonIgnore]
    public bool AiKeySaved { get; set; }

    [JsonPropertyName("appearance_material")]
    public string AppearanceMaterial { get; set; } = "acrylic";

    [JsonPropertyName("appearance_clarity")]
    public string AppearanceClarity { get; set; } = "standard";

    [JsonPropertyName("appearance_theme")]
    public string AppearanceTheme { get; set; } = "system";

    [JsonPropertyName("reduce_motion")]
    public bool ReduceMotion { get; set; }

    [JsonPropertyName("auto_check_updates")]
    public bool AutoCheckUpdates { get; set; } = true;
}
