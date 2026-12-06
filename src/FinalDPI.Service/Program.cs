var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "FinalDPI");
var host = builder.Build();
host.Run();
