using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ServiceB.Services
{
    public class CloudComputeService : CloudCompute.CloudComputeBase
    {
        private const int MaxInstancesPerAllocation = 2;

        private readonly object lockObject = new();

        // Seed data for assignment number 2235 (capacity = N + 20, then +5, +10)
        private static readonly Dictionary<string, int> InitialCredits = new()
        {
            { "2235-R1", 2255 },
            { "2235-R2", 2260 },
            { "2235-R3", 2265 }
        };

        private readonly Dictionary<string, int> totalCredits = new();
        private readonly Dictionary<string, int> availableCredits = new();

        private sealed record Reservation(
            string ResourceId,
            int InstanceCount,
            string InstanceType,
            int Credits);

        private readonly Dictionary<string, Reservation> reservations = new();
        private readonly HashSet<string> usedReservationIds = new();

        public CloudComputeService()
        {
            Seed();
        }

        private void Seed()
        {
            totalCredits.Clear();
            availableCredits.Clear();
            reservations.Clear();
            usedReservationIds.Clear();

            foreach (var item in InitialCredits)
            {
                totalCredits[item.Key] = item.Value;
                availableCredits[item.Key] = item.Value;
            }
        }

        public override Task<AvailabilityReply> GetAvailability(
            AvailabilityRequest request,
            ServerCallContext context)
        {
            lock (lockObject)
            {
                if (!availableCredits.ContainsKey(request.ResourceId))
                    throw new RpcException(new Status(StatusCode.NotFound, "Resource not found."));

                return Task.FromResult(new AvailabilityReply
                {
                    ResourceId = request.ResourceId,
                    TotalCredits = totalCredits[request.ResourceId],
                    AvailableCredits = availableCredits[request.ResourceId]
                });
            }
        }

        public override Task<OperationReply> AllocateCredits(
            ComputeCreditRequest request,
            ServerCallContext context)
        {
            lock (lockObject)
            {
                if (!availableCredits.ContainsKey(request.ResourceId))
                    return Reply(false, "Resource not found.", 0);

                if (string.IsNullOrWhiteSpace(request.ReservationId))
                    return Reply(false, "Reservation ID is required.",
                        availableCredits[request.ResourceId]);

                if (usedReservationIds.Contains(request.ReservationId))
                    return Reply(false, "Reservation ID has already been used.",
                        availableCredits[request.ResourceId]);

                if (!TryCalculateCredits(request, out var requiredCredits, out var error))
                    return Reply(false, error, availableCredits[request.ResourceId]);

                if (availableCredits[request.ResourceId] < requiredCredits)
                    return Reply(false, "Not enough compute credits.",
                        availableCredits[request.ResourceId]);

                availableCredits[request.ResourceId] -= requiredCredits;

                reservations.Add(request.ReservationId, new Reservation(
                    request.ResourceId,
                    request.InstanceCount,
                    request.InstanceType,
                    requiredCredits));

                usedReservationIds.Add(request.ReservationId);

                return Reply(true, "Credits allocated successfully.",
                    availableCredits[request.ResourceId]);
            }
        }

        public override Task<OperationReply> AdjustCredits(
            ComputeCreditRequest request,
            ServerCallContext context)
        {
            lock (lockObject)
            {
                if (!availableCredits.ContainsKey(request.ResourceId))
                    return Reply(false, "Resource not found.", 0);

                if (string.IsNullOrWhiteSpace(request.ReservationId))
                    return Reply(false, "Reservation ID is required.",
                        availableCredits[request.ResourceId]);

                if (!reservations.TryGetValue(request.ReservationId, out var current))
                    return Reply(false, "Reservation not found or already released.",
                        availableCredits[request.ResourceId]);

                if (current.ResourceId != request.ResourceId)
                    return Reply(false, "Reservation details do not match.",
                        availableCredits[request.ResourceId]);

                if (!TryCalculateCredits(request, out var newCredits, out var error))
                    return Reply(false, error, availableCredits[request.ResourceId]);

                var delta = newCredits - current.Credits;

                if (delta > availableCredits[request.ResourceId])
                    return Reply(false, "Not enough compute credits.",
                        availableCredits[request.ResourceId]);

                // Validation passed: apply atomically (nothing changed before this point)
                availableCredits[request.ResourceId] -= delta;

                reservations[request.ReservationId] = new Reservation(
                    request.ResourceId,
                    request.InstanceCount,
                    request.InstanceType,
                    newCredits);

                return Reply(true, "Credits adjusted successfully.",
                    availableCredits[request.ResourceId]);
            }
        }

        public override Task<OperationReply> ReleaseCredits(
            ComputeCreditRequest request,
            ServerCallContext context)
        {
            lock (lockObject)
            {
                if (string.IsNullOrWhiteSpace(request.ReservationId))
                    return Reply(false, "Reservation ID is required.", 0);

                if (!reservations.TryGetValue(request.ReservationId, out var reservation))
                    return Reply(false, "Reservation not found or already released.", 0);

                if (reservation.ResourceId != request.ResourceId ||
                    reservation.InstanceCount != request.InstanceCount ||
                    reservation.InstanceType != request.InstanceType)
                {
                    return Reply(false, "Reservation details do not match.",
                        availableCredits[reservation.ResourceId]);
                }

                availableCredits[reservation.ResourceId] += reservation.Credits;
                reservations.Remove(request.ReservationId);

                return Reply(true, "Credits released successfully.",
                    availableCredits[reservation.ResourceId]);
            }
        }

        public override Task<OperationReply> ResetData(
            ResetRequest request,
            ServerCallContext context)
        {
            lock (lockObject)
            {
                Seed();
                return Reply(true, "Initial data restored.", 0);
            }
        }

        private static bool TryCalculateCredits(
            ComputeCreditRequest request,
            out int credits,
            out string error)
        {
            credits = 0;
            error = string.Empty;

            if (request.InstanceCount < 1 || request.InstanceCount > MaxInstancesPerAllocation)
            {
                error = "Instance count must be between 1 and 2.";
                return false;
            }

            int creditsPerInstance;

            if (request.InstanceType == "Standard")
                creditsPerInstance = 1;
            else if (request.InstanceType == "Premium")
                creditsPerInstance = 2;
            else
            {
                error = "Invalid instance type.";
                return false;
            }

            credits = request.InstanceCount * creditsPerInstance;
            return true;
        }

        private static Task<OperationReply> Reply(
            bool success, string message, int available)
        {
            return Task.FromResult(new OperationReply
            {
                Success = success,
                Message = message,
                AvailableCredits = available
            });
        }
    }
}
