using DeutschTrainer.Bot;
using DeutschTrainer.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot;

var settings = Settings.Load();
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settings.Database))!);
var builder = Host.CreateApplicationBuilder(args);
// Do not log HTTP URLs: Telegram embeds the bot token in its request path.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddDbContext<TrainerDb>(o => o.UseSqlite(new SqliteConnectionStringBuilder { DataSource = settings.Database, ForeignKeys = true }.ToString()));
builder.Services.AddSingleton(new TelegramBotClient(settings.Token));
builder.Services.AddSingleton<ISpeech>(_ => settings.SpeechProvider == "edge"
    ? new EdgeSpeech(settings.Voice)
    : new AzureSpeech(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, settings.Region, settings.SpeechKey, settings.Voice));
builder.Services.AddHostedService<TrainerWorker>();
await builder.Build().RunAsync();
