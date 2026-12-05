// <copyright file="DispatchSafetyGatesAdvisoryTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue.Dispatch;
using FluentAssertions;
using Xunit;

namespace Farm.Infrastructure.Tests.Dispatch;

/// <summary>
/// Issue #3947: material, enclosure, hardened-nozzle and spool evidence never block dispatch;
/// physical capabilities such as a heated bed remain hard gates.
/// </summary>
public sealed class DispatchSafetyGatesAdvisoryTests
{
    [Theory]
    [InlineData("ABS")]
    [InlineData("enclosure")]
    [InlineData("hardened_nozzle")]
    public void EvaluateHardware_MaterialOrEnclosureOrHardenedRequirement_DoesNotBlock(string capability)
    {
        PrintJob job = CreateJob(JobKind.Standard, capability);
        Printer printer = CreatePrinter();

        DispatchSafetyGates.EvaluateHardware(job, printer).Should().BeNull();
    }

    [Fact]
    public void EvaluateHardware_MissingHeatedBed_StillBlocks()
    {
        PrintJob job = CreateJob(JobKind.Standard, "heated_bed");
        Printer printer = CreatePrinter();

        DispatchSafetyGates.EvaluateHardware(job, printer)!.ErrorCode.Should().Be("capabilities_unsatisfied");
    }

    [Theory]
    [InlineData(JobKind.Standard)]
    [InlineData(JobKind.FilamentCalibration)]
    public void EvaluateFilament_NoSpoolOrMismatchedMaterial_DoesNotBlock(JobKind kind)
    {
        PrintJob job = CreateJob(kind);
        job.RequiredMaterialType = "PETG";
        job.EstimatedFilamentUsage = 500;
        Printer printer = CreatePrinter();
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 1,
            CurrentMaterial = "PLA",
            CurrentSpoolId = 7,
        });

        DispatchSafetyGates.EvaluateFilament(job, printer).Should().BeNull();
    }

    private static PrintJob CreateJob(JobKind kind, params string[] capabilities) => new()
    {
        Id = Guid.NewGuid(),
        JobKind = kind,
        RequiredCapabilities = capabilities,
    };

    private static Printer CreatePrinter()
    {
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            HasHeatedBed = false,
            HasEnclosure = false,
        };
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 0,
            IsPrimary = true,
            NozzleIsHardened = false,
            SupportedMaterials = ["PLA"],
        });
        return printer;
    }
}
