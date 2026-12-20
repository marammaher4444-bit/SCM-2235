using System;
using System.ComponentModel.DataAnnotations;

namespace ServiceA.Models
{
    public class Allocation
    {
        public int Id { get; set; }

        public Guid ReservationId { get; set; } = Guid.NewGuid();

        [Required]
        [StringLength(100)]
        public string CustomerName { get; set; } = string.Empty;

        [Required]
        public string ResourceId { get; set; } = string.Empty;

        [Range(1, 2)]
        public int InstanceCount { get; set; }

        [Required]
        [RegularExpression("Standard|Premium")]
        public string InstanceType { get; set; } = string.Empty;

        public int ComputeCredits =>
            InstanceCount * (InstanceType == "Premium" ? 2 : 1);
    }
}
