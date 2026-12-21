namespace WindowsAppClassifier;

/// <summary>The state of a single activity signal.</summary>
public enum ActivityState
{
    /// <summary>No usable observation is available.</summary>
    Unknown,
    /// <summary>A provider explicitly reports that the signal is inactive.</summary>
    Inactive,
    /// <summary>A provider explicitly reports that the signal is active.</summary>
    Active,
    /// <summary>The provider does not expose this signal.</summary>
    Unsupported
}
