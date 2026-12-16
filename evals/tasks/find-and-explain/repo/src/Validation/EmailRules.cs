namespace Crm.Validation;

internal static class EmailRules
{
    public static bool IsValid(string address)
    {
        int at = address.IndexOf('@');
        return at > 0 && at < address.Length - 3 && address.IndexOf('.', at) > at + 1;
    }
}
