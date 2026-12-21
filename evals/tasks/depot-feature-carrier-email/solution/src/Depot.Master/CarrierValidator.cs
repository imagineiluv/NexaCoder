using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class CarrierValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Carrier carrier)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(carrier.Name)) problems.Add("Name is needed.");
            if (carrier.Name.Length > 40) problems.Add("Name has at most 40 characters.");
            if (string.IsNullOrWhiteSpace(carrier.Phone)) problems.Add("Phone is needed.");
            if (carrier.Phone.Length > 20) problems.Add("Phone has at most 20 characters.");
            if (carrier.MaxKilos <= 0) problems.Add("Max kilos must be more than zero.");
            if (carrier.FeePerParcel < 0) problems.Add("Fee per parcel must be at least 0.");
            if (carrier.Email.Length > 0 && carrier.Email.IndexOf('@') <= 0) problems.Add("Email is not an email address.");
            return problems;
        }
    }
}
