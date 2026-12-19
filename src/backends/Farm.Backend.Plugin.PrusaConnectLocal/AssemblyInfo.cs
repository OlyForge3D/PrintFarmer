using System.Runtime.CompilerServices;
using Farm.Backend.Plugin.Core;

[assembly: BackendPlugin(6, "Prusa Connect Local Backend Plugin", "1.0.0", Description = "Read-only plugin for Prusa printers managed by a Prusa Connect Local server")]
[assembly: InternalsVisibleTo("Farm.Web.Api.Tests")]
[assembly: InternalsVisibleTo("Farm.Backend.Plugins.Tests")]
