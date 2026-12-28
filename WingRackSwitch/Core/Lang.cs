namespace WingRackSwitch.Core;

/// <summary>Interface language, chosen by hand in the settings.</summary>
public enum Language
{
    Ru,
    En,
}

/// <summary>The language the interface speaks, fixed at launch: a new setting applies after a restart.</summary>
public static class Lang
{
    public static bool English { get; set; }

    /// <summary>The text in the interface language: both versions sit side by side at the call site.</summary>
    public static string L(string ru, string en) => English ? en : ru;

    /// <summary>A name in the quotes of the interface language: «Kick» or “Kick”.</summary>
    public static string Quoted(string name) => L($"«{name}»", $"“{name}”");
}
