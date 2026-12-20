using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using ServiceA.Models;
using ServiceA.Services;
using ServiceB;
using Grpc.Core;

namespace ServiceA.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class AllocationsController : ControllerBase
    {
        private static readonly List<Allocation> allocations = new();
        private static readonly SemaphoreSlim allocationLock = new(1, 1);

        private readonly CloudCompute.CloudComputeClient _grpcClient;
        private readonly ResourceWebSocketManager _webSocketManager;

        public AllocationsController(
            CloudCompute.CloudComputeClient grpcClient,
            ResourceWebSocketManager webSocketManager)
        {
            _grpcClient = grpcClient;
            _webSocketManager = webSocketManager;
        }

        // Maps a rejected gRPC reply to an HTTP status code.
        private IActionResult Fail(OperationReply reply)
        {
            var body = new { error = reply.Message };

            if (reply.Message.StartsWith("Resource not found"))
                return NotFound(body);                 // 404

            if (reply.Message.StartsWith("Not enough"))
                return Conflict(body);                 // 409 insufficient capacity

            return BadRequest(body);                   // 400
        }

        private static ComputeCreditRequest ToRequest(
            string resourceId, int count, string type, Guid reservationId) =>
            new()
            {
                ResourceId = resourceId,
                InstanceCount = count,
                InstanceType = type,
                ReservationId = reservationId.ToString()
            };

        private Task NotifyAsync(
            string eventType, Allocation allocation,
            string resourceId, int remaining) =>
            _webSocketManager.NotifyAsync(resourceId, new
            {
                type = eventType,
                eventType,
                transactionId = allocation.Id,
                resourceId,
                remainingCapacity = remaining,
                allocation
            });

        [HttpGet]
        public async Task<IActionResult> GetAllAllocations()
        {
            await allocationLock.WaitAsync();
            try
            {
                return Ok(allocations.ToList());
            }
            finally
            {
                allocationLock.Release();
            }
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetAllocation(int id)
        {
            await allocationLock.WaitAsync();
            try
            {
                var allocation = allocations.FirstOrDefault(a => a.Id == id);

                if (allocation == null)
                    return NotFound(new { error = "Allocation not found." });

                return Ok(allocation);
            }
            finally
            {
                allocationLock.Release();
            }
        }

        [HttpPost]
        public async Task<IActionResult> CreateAllocation(Allocation allocation)
        {
            await allocationLock.WaitAsync();
            try
            {
                allocation.ReservationId = Guid.NewGuid();

                var result = await _grpcClient.AllocateCreditsAsync(
                    ToRequest(
                        allocation.ResourceId,
                        allocation.InstanceCount,
                        allocation.InstanceType,
                        allocation.ReservationId));

                if (!result.Success)
                    return Fail(result);

                allocation.Id = allocations.Count == 0
                    ? 1
                    : allocations.Max(a => a.Id) + 1;

                allocations.Add(allocation);

                await NotifyAsync(
                    "allocation_created",
                    allocation,
                    allocation.ResourceId,
                    result.AvailableCredits);

                return CreatedAtAction(
                    nameof(GetAllocation),
                    new { id = allocation.Id },
                    allocation);
            }
            catch (RpcException ex)
            {
                // Service B failed: do NOT return a successful transaction
                return StatusCode(503, new { error = "Availability service unavailable: " + ex.Status.Detail });
            }
            finally
            {
                allocationLock.Release();
            }
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateAllocation(
            int id,
            Allocation updated)
        {
            await allocationLock.WaitAsync();
            try
            {
                var allocation = allocations.FirstOrDefault(a => a.Id == id);

                if (allocation == null)
                    return NotFound(new { error = "Allocation not found." });

                var oldResourceId = allocation.ResourceId;

                if (oldResourceId == updated.ResourceId)
                {
                    // Same resource: one atomic gRPC adjust; a rejection changes nothing.
                    var adjust = await _grpcClient.AdjustCreditsAsync(
                        ToRequest(
                            updated.ResourceId,
                            updated.InstanceCount,
                            updated.InstanceType,
                            allocation.ReservationId));

                    if (!adjust.Success)
                        return Fail(adjust);

                    allocation.CustomerName = updated.CustomerName;
                    allocation.InstanceCount = updated.InstanceCount;
                    allocation.InstanceType = updated.InstanceType;

                    await NotifyAsync(
                        "allocation_updated",
                        allocation,
                        allocation.ResourceId,
                        adjust.AvailableCredits);

                    return Ok(allocation);
                }

                // Different resource: reserve on the new one FIRST, then release the old one.
                var newReservationId = Guid.NewGuid();

                var allocate = await _grpcClient.AllocateCreditsAsync(
                    ToRequest(
                        updated.ResourceId,
                        updated.InstanceCount,
                        updated.InstanceType,
                        newReservationId));

                if (!allocate.Success)
                    return Fail(allocate); // old reservation untouched

                OperationReply release;

                try
                {
                    release = await _grpcClient.ReleaseCreditsAsync(
                        ToRequest(
                            allocation.ResourceId,
                            allocation.InstanceCount,
                            allocation.InstanceType,
                            allocation.ReservationId));
                }
                catch (RpcException)
                {
                    await TryReleaseAsync(updated, newReservationId);
                    throw;
                }

                if (!release.Success)
                {
                    await TryReleaseAsync(updated, newReservationId);
                    return StatusCode(500, new { error = "Update failed: " + release.Message });
                }

                allocation.CustomerName = updated.CustomerName;
                allocation.ResourceId = updated.ResourceId;
                allocation.InstanceCount = updated.InstanceCount;
                allocation.InstanceType = updated.InstanceType;
                allocation.ReservationId = newReservationId;

                await NotifyAsync(
                    "allocation_updated", allocation,
                    oldResourceId, release.AvailableCredits);

                await NotifyAsync(
                    "allocation_updated", allocation,
                    allocation.ResourceId, allocate.AvailableCredits);

                return Ok(allocation);
            }
            catch (RpcException ex)
            {
                return StatusCode(503, new { error = "Availability service unavailable: " + ex.Status.Detail });
            }
            finally
            {
                allocationLock.Release();
            }
        }

        [Authorize(Roles = "Admin")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteAllocation(int id)
        {
            await allocationLock.WaitAsync();
            try
            {
                var allocation = allocations.FirstOrDefault(a => a.Id == id);

                if (allocation == null)
                    return NotFound(new { error = "Allocation not found." });

                var result = await _grpcClient.ReleaseCreditsAsync(
                    ToRequest(
                        allocation.ResourceId,
                        allocation.InstanceCount,
                        allocation.InstanceType,
                        allocation.ReservationId));

                if (!result.Success)
                    return Fail(result); // keep the allocation; no duplicate release

                allocations.Remove(allocation);

                await NotifyAsync(
                    "allocation_deleted",
                    allocation,
                    allocation.ResourceId,
                    result.AvailableCredits);

                return NoContent();
            }
            catch (RpcException ex)
            {
                return StatusCode(503, new { error = "Availability service unavailable: " + ex.Status.Detail });
            }
            finally
            {
                allocationLock.Release();
            }
        }

        // Restores the initial seed data in both services (admin only).
        [Authorize(Roles = "Admin")]
        [HttpPost("reset")]
        public async Task<IActionResult> Reset()
        {
            await allocationLock.WaitAsync();
            try
            {
                var result = await _grpcClient.ResetDataAsync(new ResetRequest());

                if (!result.Success)
                    return StatusCode(500, new { error = result.Message });

                allocations.Clear();

                return Ok(new { message = "Initial data restored." });
            }
            catch (RpcException ex)
            {
                return StatusCode(503, new { error = "Availability service unavailable: " + ex.Status.Detail });
            }
            finally
            {
                allocationLock.Release();
            }
        }

        private async Task TryReleaseAsync(Allocation a, Guid reservationId)
        {
            try
            {
                await _grpcClient.ReleaseCreditsAsync(
                    ToRequest(a.ResourceId, a.InstanceCount, a.InstanceType, reservationId));
            }
            catch (RpcException)
            {
                // best effort compensation
            }
        }
    }
}
