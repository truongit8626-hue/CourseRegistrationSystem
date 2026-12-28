using Microsoft.EntityFrameworkCore;
using Registration.API.Data;
using Registration.API.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Connection string 'DefaultConnection' is missing or empty.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddScoped<IRegistrationWorkflowService, RegistrationWorkflowService>();
builder.Services.AddOptions<RegistrationRecoveryOptions>()
    .Bind(builder.Configuration.GetSection(RegistrationRecoveryOptions.SectionName))
    .Validate(options => options.ScanInterval > TimeSpan.Zero,
        "RegistrationRecovery:ScanInterval must be greater than zero.")
    .Validate(options => options.MinimumAge >= TimeSpan.Zero,
        "RegistrationRecovery:MinimumAge must not be negative.")
    .Validate(options => options.BatchSize > 0,
        "RegistrationRecovery:BatchSize must be greater than zero.")
    .ValidateOnStart();
builder.Services.AddHostedService<RegistrationRecoveryWorker>();

var courseCapacityServiceUrl = builder.Configuration["Grpc:CourseCapacityServiceUrl"];
if (string.IsNullOrWhiteSpace(courseCapacityServiceUrl))
{
    throw new InvalidOperationException(
        "Configuration value 'Grpc:CourseCapacityServiceUrl' is missing or empty.");
}

if (!Uri.TryCreate(courseCapacityServiceUrl, UriKind.Absolute, out var courseCapacityServiceUri)
    || (courseCapacityServiceUri.Scheme != Uri.UriSchemeHttp
        && courseCapacityServiceUri.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException(
        "Configuration value 'Grpc:CourseCapacityServiceUrl' must be a valid absolute HTTP or HTTPS URI.");
}

builder.Services.AddGrpcClient<CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient>(options =>
{
    options.Address = courseCapacityServiceUri;
});

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.Run();
