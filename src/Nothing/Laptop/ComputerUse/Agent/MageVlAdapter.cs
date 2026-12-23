namespace Nothing.ComputerUse;

/// <summary>
/// Model identification and metadata helpers for Microsoft Mage-VL-Cowork 4B,
/// Nothing Computer Use's default hybrid vision + GUI/shell model.
/// </summary>
internal static class MageVlAdapter
{
    public const string DefaultSlotName = "microsoft/Mage-VL-Cowork-GGUF";
    public const string DefaultModelFile = "Mage-VL-Cowork-IQ4_XS.gguf";
    public const string DefaultMmprojFile = "mmproj-Mage-VL-Cowork-Q8_0.gguf";

    public static bool IsMageVlModel(ModelSlot? model) =>
        model is not null &&
        (model.Name.Contains("mage-vl", StringComparison.OrdinalIgnoreCase) ||
         model.Name.Contains("mage_vl", StringComparison.OrdinalIgnoreCase) ||
         model.Name.Contains("magevl", StringComparison.OrdinalIgnoreCase) ||
         model.DisplayName.Contains("mage-vl", StringComparison.OrdinalIgnoreCase) ||
         model.DisplayName.Contains("magevl", StringComparison.OrdinalIgnoreCase));
}
