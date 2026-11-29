using Vergil.Core.Models;

namespace Vergil.Core.Contracts;

/// <summary>
/// Supplies non-privileged application foundation metadata and subsystem availability states.
/// </summary>
public interface IApplicationMetadataProvider
{
    ApplicationMetadata GetApplicationMetadata();
}
