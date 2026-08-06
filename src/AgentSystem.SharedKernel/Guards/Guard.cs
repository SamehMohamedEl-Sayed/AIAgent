using System.Runtime.CompilerServices;

namespace AgentSystem.SharedKernel.Guards;

/// <summary>
/// Argument precondition helpers. Used mostly inside domain constructors so that
/// an aggregate can never be built in an invalid state.
/// </summary>
public static class Guard
{
    public static T AgainstNull<T>(T? value, [CallerArgumentExpression(nameof(value))] string? name = null)
        where T : class
        => value ?? throw new ArgumentNullException(name);

    public static string AgainstNullOrWhiteSpace(string? value, [CallerArgumentExpression(nameof(value))] string? name = null)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value cannot be null or whitespace.", name)
            : value;

    public static string AgainstLongerThan(string value, int maxLength, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value.Length > maxLength
            ? throw new ArgumentException($"Value exceeds the maximum length of {maxLength}.", name)
            : value;

    public static Guid AgainstEmpty(Guid value, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value == Guid.Empty
            ? throw new ArgumentException("Value cannot be an empty GUID.", name)
            : value;

    public static int AgainstNegative(int value, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value < 0
            ? throw new ArgumentOutOfRangeException(name, value, "Value cannot be negative.")
            : value;

    public static decimal AgainstNegative(decimal value, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value < 0m
            ? throw new ArgumentOutOfRangeException(name, value, "Value cannot be negative.")
            : value;

    public static int AgainstOutOfRange(int value, int min, int max, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value < min || value > max
            ? throw new ArgumentOutOfRangeException(name, value, $"Value must be between {min} and {max}.")
            : value;

    public static double AgainstOutOfRange(double value, double min, double max, [CallerArgumentExpression(nameof(value))] string? name = null)
        => value < min || value > max
            ? throw new ArgumentOutOfRangeException(name, value, $"Value must be between {min} and {max}.")
            : value;

    public static void Against(bool condition, string message)
    {
        if (condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
