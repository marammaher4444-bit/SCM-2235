using CoreWCF;
using System.Threading.Tasks;

namespace ServiceA.Soap
{
    [ServiceContract]
    public interface IAvailabilitySoap
    {
        [OperationContract]
        Task<SoapAvailabilityReply> GetAvailability(string resourceId);
    }

    public class SoapAvailabilityReply
    {
        public string ResourceId { get; set; } = "";
        public int TotalCredits { get; set; }
        public int AvailableCredits { get; set; }
    }
}
