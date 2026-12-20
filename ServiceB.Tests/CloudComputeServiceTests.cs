using System.Threading.Tasks;
using Grpc.Core;
using ServiceB;
using ServiceB.Services;
using Xunit;

namespace ServiceB.Tests;

public class CloudComputeServiceTests
{
    [Theory]
    [InlineData("2235-R1", 2255)]
    [InlineData("2235-R2", 2260)]
    [InlineData("2235-R3", 2265)]
    public async Task GetAvailability_ReturnsInitialCapacity(
        string resourceId, int expectedCredits)
    {
        var service = new CloudComputeService();

        var result = await service.GetAvailability(
            new AvailabilityRequest { ResourceId = resourceId }, null!);

        Assert.Equal(expectedCredits, result.TotalCredits);
        Assert.Equal(expectedCredits, result.AvailableCredits);
    }

    [Fact]
    public async Task AllocateStandard_DecreasesCredits()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "standard-1",
                ResourceId = "2235-R1",
                InstanceCount = 1,
                InstanceType = "Standard"
            }, null!);

        Assert.True(result.Success);
        Assert.Equal(2254, result.AvailableCredits);
    }

    [Fact]
    public async Task AllocatePremium_DecreasesCorrectCredits()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "premium-1",
                ResourceId = "2235-R1",
                InstanceCount = 2,
                InstanceType = "Premium"
            }, null!);

        Assert.True(result.Success);
        Assert.Equal(2251, result.AvailableCredits);
    }

    [Fact]
    public async Task InvalidInstanceCount_DoesNotChangeCredits()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "invalid-count",
                ResourceId = "2235-R1",
                InstanceCount = 3,
                InstanceType = "Standard"
            }, null!);

        Assert.False(result.Success);
        Assert.Equal(2255, result.AvailableCredits);
    }

    [Fact]
    public async Task InvalidInstanceType_DoesNotChangeCredits()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "invalid-type",
                ResourceId = "2235-R1",
                InstanceCount = 1,
                InstanceType = "Invalid"
            }, null!);

        Assert.False(result.Success);
        Assert.Equal(2255, result.AvailableCredits);
    }

    [Fact]
    public async Task UnknownResource_AllocationFails()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "unknown-resource",
                ResourceId = "Unknown",
                InstanceCount = 1,
                InstanceType = "Standard"
            }, null!);

        Assert.False(result.Success);
        Assert.Equal("Resource not found.", result.Message);
    }

    [Fact]
    public async Task MissingReservationId_AllocationFails()
    {
        var service = new CloudComputeService();

        var result = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ResourceId = "2235-R1",
                InstanceCount = 1,
                InstanceType = "Standard"
            }, null!);

        Assert.False(result.Success);
        Assert.Equal("Reservation ID is required.", result.Message);
        Assert.Equal(2255, result.AvailableCredits);
    }

    [Fact]
    public async Task DuplicateRelease_IsRejected()
    {
        var service = new CloudComputeService();

        var request = new ComputeCreditRequest
        {
            ReservationId = "duplicate-release",
            ResourceId = "2235-R1",
            InstanceCount = 1,
            InstanceType = "Standard"
        };

        var allocation = await service.AllocateCredits(request, null!);
        Assert.True(allocation.Success);

        var firstRelease = await service.ReleaseCredits(request, null!);
        Assert.True(firstRelease.Success);
        Assert.Equal(2255, firstRelease.AvailableCredits);

        var secondRelease = await service.ReleaseCredits(request, null!);
        Assert.False(secondRelease.Success);
        Assert.Equal(
            "Reservation not found or already released.",
            secondRelease.Message);

        var availability = await service.GetAvailability(
            new AvailabilityRequest { ResourceId = "2235-R1" }, null!);

        Assert.Equal(2255, availability.AvailableCredits);
    }

    [Fact]
    public async Task ReleaseWithIncorrectDetails_IsRejected()
    {
        var service = new CloudComputeService();

        var allocation = await service.AllocateCredits(
            new ComputeCreditRequest
            {
                ReservationId = "mismatch-1",
                ResourceId = "2235-R1",
                InstanceCount = 1,
                InstanceType = "Standard"
            }, null!);

        Assert.True(allocation.Success);

        var release = await service.ReleaseCredits(
            new ComputeCreditRequest
            {
                ReservationId = "mismatch-1",
                ResourceId = "2235-R1",
                InstanceCount = 2,
                InstanceType = "Standard"
            }, null!);

        Assert.False(release.Success);
        Assert.Equal("Reservation details do not match.", release.Message);
        Assert.Equal(2254, release.AvailableCredits);
    }

    [Fact]
    public async Task ReleasedReservationId_CannotBeReused()
    {
        var service = new CloudComputeService();

        var request = new ComputeCreditRequest
        {
            ReservationId = "reuse-1",
            ResourceId = "2235-R1",
            InstanceCount = 1,
            InstanceType = "Standard"
        };

        var allocation = await service.AllocateCredits(request, null!);
        Assert.True(allocation.Success);

        var release = await service.ReleaseCredits(request, null!);
        Assert.True(release.Success);

        var secondAllocation = await service.AllocateCredits(request, null!);

        Assert.False(secondAllocation.Success);
        Assert.Equal(
            "Reservation ID has already been used.",
            secondAllocation.Message);
        Assert.Equal(2255, secondAllocation.AvailableCredits);
    }

    [Fact]
    public async Task Adjust_SameResource_ChangesCreditsByDelta()
    {
        var service = new CloudComputeService();

        var request = new ComputeCreditRequest
        {
            ReservationId = "adjust-1",
            ResourceId = "2235-R1",
            InstanceCount = 1,
            InstanceType = "Standard"
        };
        Assert.True((await service.AllocateCredits(request, null!)).Success);

        request.InstanceCount = 2;
        request.InstanceType = "Premium"; // 1 credit -> 4 credits
        var adjust = await service.AdjustCredits(request, null!);

        Assert.True(adjust.Success);
        Assert.Equal(2251, adjust.AvailableCredits);
    }

    [Fact]
    public async Task Adjust_InvalidRequest_LeavesStateUnchanged()
    {
        var service = new CloudComputeService();

        var request = new ComputeCreditRequest
        {
            ReservationId = "adjust-2",
            ResourceId = "2235-R1",
            InstanceCount = 1,
            InstanceType = "Standard"
        };
        Assert.True((await service.AllocateCredits(request, null!)).Success);

        request.InstanceCount = 3; // violates "at most 2 instances"
        var adjust = await service.AdjustCredits(request, null!);

        Assert.False(adjust.Success);
        Assert.Equal(2254, adjust.AvailableCredits);
    }

    [Fact]
    public async Task Reset_RestoresInitialCapacity()
    {
        var service = new CloudComputeService();

        await service.AllocateCredits(new ComputeCreditRequest
        {
            ReservationId = "reset-1",
            ResourceId = "2235-R2",
            InstanceCount = 2,
            InstanceType = "Premium"
        }, null!);

        var reset = await service.ResetData(new ResetRequest(), null!);
        Assert.True(reset.Success);

        var availability = await service.GetAvailability(
            new AvailabilityRequest { ResourceId = "2235-R2" }, null!);

        Assert.Equal(2260, availability.AvailableCredits);
    }
}
