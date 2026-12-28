namespace SessionHopper;

/// <summary>An error with a message for the user (Swift: <c>HopperError</c>).</summary>
public sealed class HopperException(string message) : Exception(message);
