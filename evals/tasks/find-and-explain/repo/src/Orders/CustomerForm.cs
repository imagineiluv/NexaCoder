using Crm.Validation;

namespace Crm.Orders;

public class CustomerForm
{
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";

    public IEnumerable<string> Errors()
    {
        if (!EmailRules.IsValid(Email)) yield return "email";
        if (!PhoneRules.IsValid(Phone)) yield return "phone";
    }
}
