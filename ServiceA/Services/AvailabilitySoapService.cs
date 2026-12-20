using CoreWCF;
using Grpc.Core;
using ServiceB;
using ServiceA.Soap;

namespace ServiceA.Services
{
    public class AvailabilitySoapService : IAvailabilitySoap
    {
        private readonly CloudCompute.CloudComputeClient _grpcClient;

        public AvailabilitySoapService(CloudCompute.CloudComputeClient grpcClient)
        {
            _grpcClient = grpcClient;
        }

        public async Task<SoapAvailabilityReply> GetAvailability(string resourceId)
        {
            if (string.IsNullOrWhiteSpace(resourceId))
                throw new FaultException("Resource ID is required.");

            try
            {
                var result = await _grpcClient.GetAvailabilityAsync(
                    new AvailabilityRequest
                    {
                        ResourceId = resourceId
                    });

                return new SoapAvailabilityReply
                {
                    ResourceId = result.ResourceId,
                    TotalCredits = result.TotalCredits,
                    AvailableCredits = result.AvailableCredits
                };
            }
            catch (RpcException ex)
            {
                throw new FaultException(ex.Status.Detail);
            }
        }
    }
}
