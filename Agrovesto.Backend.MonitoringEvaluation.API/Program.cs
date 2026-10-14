using Agrovesto.Backend.API.Hosting;

var app = NomaosMicroserviceHost.Build(args, "monitoring-evaluation", [
    "Agrovesto.Backend.API.Controllers.V2.Public.MandEController"
]);
app.Run();

// Exposes the (otherwise compiler-generated) Program type so integration
// tests can host the REAL startup pipeline via WebApplicationFactory<Program>.
public partial class Program;
