var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume();

var db = postgres.AddDatabase("agents-platform", "agents_platform");

var controlPlane = builder.AddProject<Projects.ControlPlane>("control-plane")
    .WithReference(db)
    .WaitFor(db)
    .WithHttpHealthCheck("/health");

var repoProxyConfigPath = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "proxy.config.json"));
if (File.Exists(repoProxyConfigPath))
{
    controlPlane.WithEnvironment("PROXY_CONFIG_PATH", repoProxyConfigPath);
}

builder.AddViteApp("web", "../Web")
    .WithReference(controlPlane)
    .WithEnvironment("CONTROL_PLANE_API_URL", controlPlane.GetEndpoint("http"))
    .WaitFor(controlPlane)
    .WithExternalHttpEndpoints()
    .PublishAsDockerFile();

builder.Build().Run();
