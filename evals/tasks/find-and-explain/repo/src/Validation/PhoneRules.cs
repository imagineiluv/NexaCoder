namespace Crm.Validation;

internal static class PhoneRules
{
    public static bool IsValid(string number) => number.Count(char.IsDigit) >= 9;
}
