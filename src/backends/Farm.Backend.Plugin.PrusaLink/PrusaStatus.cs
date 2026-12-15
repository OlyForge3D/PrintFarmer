#pragma warning disable S1006, CS1998, S1939 // Default parameters, async methods, and explicit interface inheritance are intentional

namespace Farm.Backend.Plugin.PrusaLink;

#pragma warning disable CA1056 // URI-like properties should not be strings (transport records)
public record PrusaStatus(bool IsOnline, string? State);

#pragma warning restore CS1066
