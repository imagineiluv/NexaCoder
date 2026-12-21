using System;

namespace Depot.Core
{
    public enum CustomerGrade
    {
        Basic,
        Silver,
        Gold,
    }

    public sealed class Customer : Entity
    {
        public Customer(string id, string name) : base(id) => Name = name;

        public string Name { get; set; }
        public string Email { get; set; } = "";
        public string Region { get; set; } = "";
        public CustomerGrade Grade { get; set; }

        /// <summary>A limit agreed with this customer; replaces the one of the grade.</summary>
        public decimal? AgreedCreditLimit { get; set; }

        /// <summary>What the customer still has to pay.</summary>
        public decimal Outstanding { get; set; }

        /// <summary>Due date of the oldest invoice that is not paid.</summary>
        public DateTime? OldestDueDate { get; set; }

        public int Points { get; set; }
    }
}
