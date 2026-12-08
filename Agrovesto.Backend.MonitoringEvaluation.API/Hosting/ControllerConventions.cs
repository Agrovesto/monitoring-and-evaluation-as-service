using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ApplicationParts;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Hosting;

/// <summary>
/// Restricts the MVC pipeline to the M&E controllers only. The shared assembly contains ~45
/// controllers belonging to other services; none of them should ever be routable here.
/// </summary>
internal sealed class MonevalControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
{
    private static readonly HashSet<string> AllowedControllers = new(StringComparer.Ordinal)
    {
        typeof(Agrovesto.Backend.API.Controllers.V2.Public.MandEController).FullName!,
        typeof(Agrovesto.Backend.MonitoringEvaluation.API.Controllers.V2.Public.MandEHealthController).FullName!
    };

    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        for (var index = feature.Controllers.Count - 1; index >= 0; index--)
        {
            if (!AllowedControllers.Contains(feature.Controllers[index].FullName!))
            {
                feature.Controllers.RemoveAt(index);
            }
        }
    }
}

/// <summary>
/// Adds <c>[ApiExplorerSettings(GroupName = "v{version}")]</c> and response annotations to every
/// controller so Swagger documents the version prefix automatically.
/// </summary>
internal sealed class ApiVersionConvention(string version) : IControllerModelConvention
{
    public void Apply(ControllerModel controller)
    {
        var groupName = $"v{version.Split('.')[0]}";
        if (controller.ApiExplorer.GroupName is null)
        {
            controller.ApiExplorer.GroupName = groupName;
            controller.ApiExplorer.IsVisible = true;
        }
    }
}

/// <summary>Documents the service title and adds standard response codes to Swagger.</summary>
internal sealed class ControllerApiDocumentationConvention(string title, string version)
    : IControllerModelConvention
{
    public void Apply(ControllerModel controller)
    {
        controller.Properties["Service"] = title;
        controller.Properties["Version"] = version;

        foreach (var action in controller.Actions)
        {
            if (action.Attributes.OfType<ProducesResponseTypeAttribute>().Any())
            {
                continue;
            }

            action.Filters.Add(new ProducesResponseTypeAttribute(StatusCodes.Status200OK));
            action.Filters.Add(new ProducesResponseTypeAttribute(StatusCodes.Status400BadRequest));
            action.Filters.Add(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized));
            action.Filters.Add(new ProducesResponseTypeAttribute(StatusCodes.Status503ServiceUnavailable));
        }
    }
}
