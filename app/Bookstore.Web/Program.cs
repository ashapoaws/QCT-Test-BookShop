using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// 1. NLog logging  (migrated from LoggingSetup.ConfigureLogging())
// ---------------------------------------------------------------------------
var loggingConfig = new LoggingConfiguration();
NLog.Targets.Target loggingTarget;

if (builder.Configuration["Services/LoggingService"] == "aws")
{
    loggingTarget = new AWSTarget { LogGroup = Constants.AppName };
}
else
{
    loggingTarget = new DebuggerTarget();
}

loggingConfig.AddTarget("aws", loggingTarget);
loggingConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = loggingConfig;

builder.Logging.ClearProviders();
builder.Logging.AddNLog();

// ---------------------------------------------------------------------------
// 2. AWS Systems Manager configuration  (migrated from ConfigurationSetup.ConfigureConfiguration())
// ---------------------------------------------------------------------------
var rootPath = "/" + Constants.AppName;
const string databasePath = "/Database";
const string authenticationPath = "/Authentication";
const string fileServicePath = "/Files";

if (builder.Configuration["Services/Database"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var request = new GetParameterRequest
    {
        Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection"
    };
    var response = ssmClient.GetParameterAsync(request).Result;
    builder.Configuration["ConnectionStrings:BookstoreDatabaseConnection"] =
        response.Parameter.Value;
}

if (builder.Configuration["Services/Authentication"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var request = new GetParametersByPathRequest
    {
        Path = $"{rootPath}{authenticationPath}/",
        Recursive = true
    };
    var response = ssmClient.GetParametersByPathAsync(request).Result;
    foreach (var parameter in response.Parameters)
    {
        var key = parameter.Name
            .Replace($"{rootPath}/", string.Empty)
            .Replace("/", ":");
        builder.Configuration[key] = parameter.Value;
    }
}

if (builder.Configuration["Services/FileService"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var request = new GetParametersByPathRequest
    {
        Path = $"{rootPath}{fileServicePath}/",
        Recursive = true
    };
    var response = ssmClient.GetParametersByPathAsync(request).Result;
    foreach (var parameter in response.Parameters)
    {
        var key = parameter.Name
            .Replace($"{rootPath}/", string.Empty)
            .Replace("/", ":");
        builder.Configuration[key] = parameter.Value;
    }
}

// ---------------------------------------------------------------------------
// 3. Autofac DI  (migrated from DependencyInjectionSetup.ConfigureDependencyInjection())
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

// EF Core DbContext registration
var connectionString = builder.Configuration.GetConnectionString("BookstoreDatabaseConnection") ?? string.Empty;
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Host.ConfigureContainer<ContainerBuilder>((context, containerBuilder) =>
{
    // Services
    containerBuilder.RegisterType<BookService>().As<IBookService>();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    containerBuilder.RegisterType<OfferService>().As<IOfferService>();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
    containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
        .As(typeof(IPaginatedList<>))
        .InstancePerLifetimeScope();

    // File service
    if (builder.Configuration["Services/FileService"] == "aws")
    {
        containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
        containerBuilder.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        var webRootPath = builder.Environment.WebRootPath
            ?? System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!;
        containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
    }

    // Image validation service
    if (builder.Configuration["Services/ImageValidationService"] == "aws")
    {
        containerBuilder.RegisterType<AmazonRekognitionClient>().As(typeof(IAmazonRekognition));
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }

    // Local authentication middleware (only needed when not using AWS Cognito)
    if (builder.Configuration["Services/Authentication"] != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
    }
});

// ---------------------------------------------------------------------------
// 4. MVC / Controllers  (migrated from Global.asax FilterConfig.RegisterGlobalFilters)
// ---------------------------------------------------------------------------
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute));
});

// ---------------------------------------------------------------------------
// 5. Authentication  (migrated from AuthenticationConfig.ConfigureAuthentication())
// ---------------------------------------------------------------------------
if (builder.Configuration["Services/Authentication"] == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie()
        .AddOpenIdConnect(options =>
        {
            options.ClientId         = builder.Configuration["Authentication:Cognito:LocalClientId"];
            options.MetadataAddress  = builder.Configuration["Authentication:Cognito:MetadataAddress"];
            options.ResponseType     = OpenIdConnectResponseType.Code;
            options.UsePkce          = true;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.SaveTokens       = true;
            options.UseTokenLifetime = false;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };

            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = context.Request.GetReturnUrl();
                    return System.Threading.Tasks.Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = context =>
                {
                    context.TokenEndpointRequest!.RedirectUri = context.Request.GetReturnUrl();
                    return System.Threading.Tasks.Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var service = context.HttpContext.RequestServices
                        .GetRequiredService<ICustomerService>();

                    var identity = (ClaimsIdentity)context.Principal!.Identity!;

                    var dto = new CreateOrUpdateCustomerDto(
                        identity.GetSub(),
                        identity.Name!,
                        identity.FindFirst(c => c.Type.Contains("givenname"))!.Value,
                        identity.FindFirst(c => c.Type.Contains("surname"))!.Value);

                    await service.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local authentication: middleware is registered via Autofac above;
    // add a no-op authentication scheme so UseAuthentication() is satisfied.
    builder.Services.AddAuthentication();
}

// ---------------------------------------------------------------------------
// 6. Build the application
// ---------------------------------------------------------------------------
var app = builder.Build();

// Run EF Core migrations and seed data
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    BookstoreDbInitializer.Initialize(db);
}

// ---------------------------------------------------------------------------
// 7. Middleware pipeline
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

// Authentication / Authorization  (migrated from OWIN pipeline)
if (builder.Configuration["Services/Authentication"] == "aws")
{
    app.UseAuthentication();
    app.UseAuthorization();
}
else
{
    // Invoke the Autofac-registered LocalAuthenticationMiddleware
    app.UseMiddleware<LocalAuthenticationMiddleware>();
    app.UseAuthorization();
}

// ---------------------------------------------------------------------------
// 8. Routing  (migrated from RouteConfig.RegisterRoutes + AreaRegistration)
// ---------------------------------------------------------------------------
app.MapControllerRoute(
    name: "areas",
    pattern: "{area:regex(Admin)}/{controller=Home}/{action=Index}/{id?}"
);

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}"
);

app.Run();
