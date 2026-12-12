using System;
using System.IO;
using System.Reflection;
using Coflnet.Payments.Models;
using Coflnet.Payments.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Stripe;
using Prometheus;
using System.Net;
using Microsoft.AspNetCore.Diagnostics;
using Newtonsoft.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using hypixel;
using Newtonsoft.Json.Converters;
using Coflnet.Payments.Configuration;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Coflnet.Payments
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }
        Counter errorCount = Metrics.CreateCounter("payments_error", "Counts the amount of error responses handed out");
        Counter badRequestCount = Metrics.CreateCounter("payments_bad_request", "Counts the responses for invalid requests");

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().AddNewtonsoftJson(json =>
            {
                json.SerializerSettings.Converters.Add(new StringEnumConverter());
                json.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
            });
            services.AddSwaggerGenNewtonsoftSupport().AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "Payments", Version = "0.0.1", License = new OpenApiLicense { Name = "MIT" } });
                // Set the comments path for the Swagger JSON and UI.
                var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                c.IncludeXmlComments(xmlPath);
            });
            var openBaoDb = Coflnet.Security.OpenBao.OpenBaoDatabaseOptions.FromEnvironment();
            if (openBaoDb.Enabled)
            {
                // Production (CockroachDB): stable username, password rotated by
                // OpenBao and supplied to Npgsql via a periodic password provider.
                var dataSource = Coflnet.Security.OpenBao.OpenBaoDatabaseCredentialProvider
                    .BuildDataSource(Configuration["DB_CONNECTION"], openBaoDb);
                services.AddSingleton(dataSource);
                services.AddDbContext<PaymentContext>(
                    dbContextOptions => dbContextOptions
                        .UseNpgsql(dataSource)
                        .ReplaceService<IHistoryRepository, CockroachHistoryRepository>()
                        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                );
            }
            else if (Configuration["DB_CONNECTION"].StartsWith("server"))
            {
                var serverVersion = new MariaDbServerVersion(new Version(Configuration["MARIADB_VERSION"]));
                services.AddDbContext<PaymentContext>(
                    dbContextOptions => dbContextOptions
                        .UseMySql(Configuration["DB_CONNECTION"], serverVersion)
                        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                );
            }
            else
                services.AddDbContext<PaymentContext>(
                    dbContextOptions => dbContextOptions
                        .UseNpgsql(Configuration["DB_CONNECTION"])
                        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                        .EnableDetailedErrors()
                );
            if(Configuration["OLD_DB_CONNECTION"] != null)
            {
                var serverVersion = new MariaDbServerVersion(new Version(Configuration["MARIADB_VERSION"]));
                Console.WriteLine("Registering old database\n--------------");
                services.AddDbContext<OldPaymentContext>(
                    dbContextOptions => dbContextOptions
                        .UseMySql(Configuration["OLD_DB_CONNECTION"], serverVersion)
                        .EnableDetailedErrors()
                );
            }
            // own context per operation, see PaymentAttemptService
            services.AddScoped(sp => new PaymentAttemptService(sp.GetRequiredService<DbContextOptions<PaymentContext>>(),
                sp.GetRequiredService<ILogger<PaymentAttemptService>>()));
            services.AddScoped<TransactionService>();
            services.AddScoped<UserService>();
            services.AddScoped<Services.SubscriptionService>();
            services.AddScoped<LemonSqueezyService>();
            services.AddScoped<ILemonSqueezyCustomerLookup>(sp => sp.GetRequiredService<LemonSqueezyService>());
            services.AddSingleton<VariantCacheService>();
            services.AddSingleton<GooglePlayService>();
            services.AddSingleton<IGooglePlayPublisher>(provider => provider.GetRequiredService<GooglePlayService>());
            services.AddSingleton<ExchangeService>();
            services.AddScoped<IRuleEngine, RuleEngine>();
            services.AddScoped<Services.ProductService>();
            services.AddScoped<LicenseService>();
            services.AddScoped<TierSlotService>();
            services.AddScoped<GroupService>();
            services.AddScoped<CreatorCodeService>();
            services.AddScoped<DiscountCodeService>();
            services.AddScoped<Services.Subscriptions.PayPalPlanCatalog>();
            services.AddScoped<Services.Subscriptions.SubscriptionRenewalPlans>();
            services.AddSingleton<Services.Subscriptions.IDirectSubscriptionCounter, Services.Subscriptions.DbDirectSubscriptionCounter>();
            services.AddSingleton<Services.Subscriptions.UsDirectSubscriptionCap>();
            services.AddSingleton<Services.Subscriptions.SubscriptionRouting>();
            services.AddSingleton<Services.Subscriptions.SubscriptionTax>();
            services.AddSingleton<Services.Subscriptions.IStripeSubscriptionGateway, Services.Subscriptions.StripeSubscriptionGateway>();
            services.AddSingleton<Services.Subscriptions.IPayPalSubscriptionApi, Services.Subscriptions.PayPalSubscriptionApi>();
            SalesRestrictions.Configure(Configuration[SalesRestrictions.ConfigKey]);
            services.AddSingleton<CoinGateService>();
            services.AddScoped<CoinGateOrderProcessor>();
            services.AddHttpClient<IIpCountryLookup, IpCountryLookup>(client =>
            {
                client.BaseAddress = new Uri(Configuration["IP_COUNTRY:BASE_URL"] ?? "https://ipapi.co/");
                client.Timeout = TimeSpan.FromSeconds(5);
            });
            services.AddHostedService<PaymentMetricService>();
            services.AddHostedService<CoinGateReconciliationService>();
            services.AddHostedService<PaymentConfirmationOutboxPublisher>();
            services.AddHostedService<SubscriptionRenewalConversionService>();
            services.AddHostedService<SubscriptionRenewalReminderService>();
            services.AddHostedService<GooglePlayReconciliationService>();

            if (string.IsNullOrEmpty(Configuration["KAFKA:BROKERS"]))
            {
                services.AddSingleton<ITransactionEventProducer, TransactionEventProducer>();
                services.AddSingleton<IPaymentEventProducer, TransactionEventProducer>();
            }
            else
            {
                services.AddSingleton<ITransactionEventProducer, KafkaTransactionEventProducer>();
                services.AddSingleton<IPaymentEventProducer, KafkaTransactionEventProducer>();
            }


            // Creating correct paypalEnvironment
            PayPalCheckoutSdk.Core.PayPalEnvironment environment;
            if (!string.IsNullOrEmpty(Configuration["PAYPAL:IS_SANDBOX"]) && bool.TryParse(Configuration["PAYPAL:IS_SANDBOX"], out bool isSandbox) && isSandbox)
            {
                Console.WriteLine("Starting paypal in SandboxMode");
                environment = new PayPalCheckoutSdk.Core.SandboxEnvironment(Configuration["PAYPAL:ID"], Configuration["PAYPAL:SECRET"]);
            }
            else
                environment = new PayPalCheckoutSdk.Core.LiveEnvironment(Configuration["PAYPAL:ID"], Configuration["PAYPAL:SECRET"]);
            services.AddSingleton(new PayPalCheckoutSdk.Core.PayPalHttpClient(environment));

            StripeConfiguration.ApiKey = Configuration["STRIPE:KEY"];
            services.AddSingleton<MigrationService>();
            services.AddHostedService(d=>d.GetRequiredService<MigrationService>());
            services.AddHostedService<LemonSqueezyInitializationService>();
            services.AddJaeger(0.1, 10);
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.UseDeveloperExceptionPage();
            app.UseSwagger();

            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "Payments v1");
                c.RoutePrefix = "api";
            });



            app.UseExceptionHandler(errorApp =>
            {
                errorApp.Run(async context =>
                {
                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                    context.Response.ContentType = "text/json";

                    var exceptionHandlerPathFeature =
                        context.Features.Get<IExceptionHandlerPathFeature>();

                    if (exceptionHandlerPathFeature?.Error is ApiException ex)
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        await context.Response.WriteAsync(
                                        ex.Slug == null ? JsonConvert.SerializeObject(new { ex.Message })
                                            : JsonConvert.SerializeObject(new { ex.Message, ex.Slug }));
                        badRequestCount.Inc();
                    }
                    else
                    {
                        using var span = OpenTracing.Util.GlobalTracer.Instance.BuildSpan("error").WithTag("error", "true").StartActive();
                        span.Span.Log(exceptionHandlerPathFeature?.Error?.Message);
                        span.Span.Log(exceptionHandlerPathFeature?.Error?.StackTrace);
                        var traceId = Dns.GetHostName().Replace("payment", "").Trim('-') + "." + span.Span.Context.TraceId;
                        await context.Response.WriteAsync(
                            JsonConvert.SerializeObject(new
                            {
                                Slug = "internal_error",
                                Message = "An unexpected internal error occured. Please check that your request is valid. If it is please report he error and include the TraceId.",
                                TraceId = traceId
                            }));
                        errorCount.Inc();
                    }
                });
            });

            app.UseRouting();
            app.UseHttpMetrics();

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMetrics();
                endpoints.MapControllers();
            });
            LogMissingVatRates(app.ApplicationServices);
        }

        /// <summary>
        /// A direct country without a usable VAT rate silently gets no direct subscription provider: say so once at startup.
        /// </summary>
        private static void LogMissingVatRates(IServiceProvider services)
        {
            var missing = services.GetRequiredService<Services.Subscriptions.SubscriptionRouting>().DirectCountriesWithoutVatRate();
            if (missing.Count == 0)
                return;
            services.GetRequiredService<ILogger<Startup>>().LogError(
                "No valid VAT rate ({Key}<country>, basis points) for direct subscription countries {Countries}: they are offered no direct Stripe/PayPal subscription",
                Services.Subscriptions.SubscriptionTax.RateKeyPrefix, string.Join(",", missing));
        }
    }
}
