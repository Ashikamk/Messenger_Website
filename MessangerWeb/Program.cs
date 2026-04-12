using System;
using MessangerWeb.Services;
using MySqlConnector;
using MessangerWeb.Hubs;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace WebsiteApplication
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
            Console.WriteLine("USING CONNECTION STRING:");

            try
            {
                using var conn = new MySqlConnection(connectionString); // ← removed stray 'c'
                conn.Open();
                Console.WriteLine("✅ Connected to MySQL successfully");
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ Database connection failed");
                Console.WriteLine(ex.Message);
            }

            builder.Services.AddControllersWithViews();
            builder.Services.AddRazorPages();

            builder.Services.AddSession(options =>
            {
                options.IdleTimeout = TimeSpan.FromMinutes(30);
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
            });

            builder.Services.AddMemoryCache();

            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options =>
                {
                    options.Cookie.Name = "WebsiteApplication.Auth";
                    options.LoginPath = "/Account/Login";
                    options.AccessDeniedPath = "/Account/AccessDenied";
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
                    options.SlidingExpiration = true;
                });

            // ← Only ONE AddSignalR call
            builder.Services.AddSignalR(options =>
            {
                options.EnableDetailedErrors = true;
                options.MaximumReceiveMessageSize = 1024 * 1024; // 1MB
                options.StreamBufferCapacity = 1024 * 1024;
                options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
                options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            });

            builder.Services.AddLogging();

            builder.Services.AddScoped<INotificationService, NotificationService>();
            builder.Services.AddScoped<IVideoCallHistoryService, VideoCallHistoryService>();
            builder.Services.AddScoped<IVideoCallParticipantService, VideoCallParticipantService>();
            builder.Services.AddSingleton<UserService>();
            builder.Services.AddHttpContextAccessor();

            var app = builder.Build();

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
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseSession();

            // ← ChatHub registered only ONCE, with options
            app.MapHub<ChatHub>("/chatHub", options =>
            {
                options.TransportMaxBufferSize = 1024 * 1024;
                options.TransportSendTimeout = TimeSpan.FromSeconds(30);
            });

            app.MapHub<VideoCallHub>("/videoCallHub", options =>
            {
                options.ApplicationMaxBufferSize = 1024 * 1024;
                options.TransportMaxBufferSize = 1024 * 1024;
                options.TransportSendTimeout = TimeSpan.FromSeconds(30);
            });

            app.MapHub<GroupHub>("/groupHub", options =>
            {
                options.TransportMaxBufferSize = 1024 * 1024;
                options.TransportSendTimeout = TimeSpan.FromSeconds(30);
            });

            app.MapHub<StudentHub>("/studentHub");

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }
    }
}