using System.Threading.Channels;
using TgHouseFinder;
using TgHouseFinder.Data;
using TgHouseFinder.Llm;
using TgHouseFinder.Pipeline;
using TgHouseFinder.Telegram;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: true);

builder.Services.Configure<TelegramApiOptions>(builder.Configuration.GetSection("TelegramApi"));
builder.Services.Configure<BotOptions>(builder.Configuration.GetSection("Bot"));
builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection("Llm"));
builder.Services.Configure<JevOptions>(builder.Configuration.GetSection("Jev"));
builder.Services.Configure<AppOptions>(builder.Configuration.GetSection("App"));

builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton(_ => Channel.CreateBounded<IncomingPost>(
    new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite }));
builder.Services.AddSingleton<OpenAiCompatibleClassifier>();
builder.Services.AddSingleton<JevClassifier>();
builder.Services.AddSingleton<SwitchingClassifier>();
builder.Services.AddSingleton<IPostClassifier>(sp => sp.GetRequiredService<SwitchingClassifier>());

builder.Services.AddSingleton<UserbotService>();
builder.Services.AddSingleton<IUserbot>(sp => sp.GetRequiredService<UserbotService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<UserbotService>());

builder.Services.AddSingleton<ControlBotService>();
builder.Services.AddSingleton<INotifier>(sp => sp.GetRequiredService<ControlBotService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ControlBotService>());

builder.Services.AddHostedService<PostProcessor>();

builder.Build().Run();
