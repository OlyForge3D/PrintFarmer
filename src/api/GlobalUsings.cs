// Global using directives for Farm.Web.Api
global using Farm.Infrastructure;
global using Farm.Infrastructure.Contracts.Setup;
global using Farm.Infrastructure.Dtos;

// Slicer module domain types used by API service implementations (adapters, file services).
// These remain as global usings until those implementations move to the slicer module (bead 1.5).
// NOTE: Farm.Slicer.Module.Services is NOT global — too many adapter bridge collisions
// (IRateLimitService, IStoredFileOperationsService, ITempPathProvider, etc.).
// Import it per-file in slicer-related files only.
