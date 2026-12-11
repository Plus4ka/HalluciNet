using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetCord;
using NetCord.Gateway;
using NetCord.Gateway.Voice;
using NetCord.Hosting.Gateway;
using NetCord.Hosting.Services;
using NetCord.Hosting.Services.ApplicationCommands;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;

// ═══════════════════════════════════════════════════════════════
//  ГЛОБАЛЬНАЯ ИНИЦИАЛИЗАЦИЯ
// ═══════════════════════════════════════════════════════════════

var token = Environment.GetEnvironmentVariable("DISCORD_TOKEN");
if (string.IsNullOrWhiteSpace(token)) { Console.WriteLine("Нет DISCORD_TOKEN"); return; }

var lmStudioUrl = Environment.GetEnvironmentVariable("LM_STUDIO_URL") ?? "http://localhost:1234/v1/chat/completions";
var modelName = Environment.GetEnvironmentVariable("LM_MODEL") ?? "local-model";
var ttsUrl = Environment.GetEnvironmentVariable("TTS_URL") ?? "http://localhost:5050/v1/audio/speech";
var ttsVoice = Environment.GetEnvironmentVariable("TTS_VOICE") ?? "alloy";
var ttsModel = Environment.GetEnvironmentVariable("TTS_MODEL") ?? "tts-1";
var dbPath = Environment.GetEnvironmentVariable("DB_PATH") ?? "bot.db";

var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
var botState = new BotState();
var dbService = new DatabaseService(dbPath);
await dbService.InitializeAsync();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(botState);
builder.Services.AddSingleton(http);
builder.Services.AddSingleton(dbService);
builder.Services.AddSingleton(new LlmConfig(lmStudioUrl, modelName, ttsUrl, ttsVoice, ttsModel));
builder.Services
    .AddDiscordGateway(options =>
    {
        options.Token = token;
        options.Intents = GatewayIntents.Guilds
                        | GatewayIntents.GuildMessages
                        | GatewayIntents.MessageContent
                        | GatewayIntents.GuildVoiceStates
                        | GatewayIntents.DirectMessages
                        | GatewayIntents.GuildMessageReactions;
    })
    .AddApplicationCommands()
    .AddGatewayHandlers(typeof(Program).Assembly);

var host = builder.Build();
host.AddModules(typeof(Program).Assembly);
await host.RunAsync();

// ═══════════════════════════════════════════════════════════════
//  КОНФИГУРАЦИЯ
// ═══════════════════════════════════════════════════════════════

public record LlmConfig(string Url, string Model, string TtsUrl, string TtsVoice, string TtsModel);

// ═══════════════════════════════════════════════════════════════
//  БАЗА ДАННЫХ (SQLite)
// ═══════════════════════════════════════════════════════════════

public class DatabaseService
{
    private readonly string _connStr;

    public DatabaseService(string path) => _connStr = $"Data Source={path}";

    public async Task InitializeAsync()
    {
        using var conn = new SqliteConnection(_connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS memory (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                guild_id TEXT NOT NULL,
                key TEXT NOT NULL,
                value TEXT NOT NULL,
                created_at TEXT DEFAULT (datetime('now'))
            );
            CREATE TABLE IF NOT EXISTS blacklist (
                guild_id TEXT NOT NULL,
                user_id TEXT NOT NULL,
                reason TEXT DEFAULT '',
                created_at TEXT DEFAULT (datetime('now')),
                PRIMARY KEY (guild_id, user_id)
            );
            CREATE TABLE IF NOT EXISTS log_channels (
                guild_id TEXT PRIMARY KEY,
                channel_id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS guild_settings (
                guild_id TEXT PRIMARY KEY,
                volume REAL DEFAULT 1.0,
                language TEXT DEFAULT 'auto',
                anti_spam_enabled INTEGER DEFAULT 1,
                anti_spam_limit INTEGER DEFAULT 5,
                anti_spam_window_sec INTEGER DEFAULT 10
            );
            CREATE INDEX IF NOT EXISTS idx_memory_guild ON memory(guild_id);
            CREATE INDEX IF NOT EXISTS idx_blacklist_guild ON blacklist(guild_id);
        ";
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection(_connStr);
        await conn.OpenAsync();
        return conn;
    }

    // ─── Memory ───
    public async Task AddMemoryAsync(ulong guildId, string key, string value)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO memory (guild_id, key, value) VALUES ($g, $k, $v)";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<(string Key, string Value)>> SearchMemoryAsync(ulong guildId, string query, int limit = 5)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT key, value FROM memory 
            WHERE guild_id = $g AND (key LIKE $q OR value LIKE $q)
            ORDER BY created_at DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$q", $"%{query}%");
        cmd.Parameters.AddWithValue("$l", limit);
        var results = new List<(string, string)>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            results.Add((reader.GetString(0), reader.GetString(1)));
        return results;
    }

    public async Task<List<(string Key, string Value)>> GetRecentMemoryAsync(ulong guildId, int limit = 10)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM memory WHERE guild_id = $g ORDER BY created_at DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$l", limit);
        var results = new List<(string, string)>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            results.Add((reader.GetString(0), reader.GetString(1)));
        return results;
    }

    // ─── Blacklist ───
    public async Task<bool> IsBlacklistedAsync(ulong guildId, ulong userId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM blacklist WHERE guild_id = $g AND user_id = $u";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$u", userId.ToString());
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(result) > 0;
    }

    public async Task AddToBlacklistAsync(ulong guildId, ulong userId, string reason)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO blacklist (guild_id, user_id, reason) VALUES ($g, $u, $r)";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$u", userId.ToString());
        cmd.Parameters.AddWithValue("$r", reason);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RemoveFromBlacklistAsync(ulong guildId, ulong userId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM blacklist WHERE guild_id = $g AND user_id = $u";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$u", userId.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    // ─── Log Channels ───
    public async Task SetLogChannelAsync(ulong guildId, ulong channelId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO log_channels (guild_id, channel_id) VALUES ($g, $c)";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$c", channelId.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<ulong?> GetLogChannelAsync(ulong guildId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT channel_id FROM log_channels WHERE guild_id = $g";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        var result = await cmd.ExecuteScalarAsync();
        return result != null && ulong.TryParse(result.ToString(), out var id) ? id : null;
    }

    // ─── Guild Settings ───
    public async Task<double> GetVolumeAsync(ulong guildId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT volume FROM guild_settings WHERE guild_id = $g";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        var result = await cmd.ExecuteScalarAsync();
        return result != null ? Convert.ToDouble(result) : 1.0;
    }

    public async Task SetVolumeAsync(ulong guildId, double volume)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO guild_settings (guild_id, volume) VALUES ($g, $v)
            ON CONFLICT(guild_id) DO UPDATE SET volume = $v";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$v", volume);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string> GetLanguageAsync(ulong guildId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT language FROM guild_settings WHERE guild_id = $g";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        var result = await cmd.ExecuteScalarAsync();
        return result?.ToString() ?? "auto";
    }

    public async Task SetLanguageAsync(ulong guildId, string lang)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO guild_settings (guild_id, language) VALUES ($g, $l)
            ON CONFLICT(guild_id) DO UPDATE SET language = $l";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$l", lang);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(bool Enabled, int Limit, int WindowSec)> GetAntiSpamSettingsAsync(ulong guildId)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT anti_spam_enabled, anti_spam_limit, anti_spam_window_sec FROM guild_settings WHERE guild_id = $g";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        using var reader = await cmd.ExecuteReaderAsync();
        if (await reader.ReadAsync())
            return (reader.GetInt32(0) == 1, reader.GetInt32(1), reader.GetInt32(2));
        return (true, 5, 10);
    }

    public async Task SetAntiSpamAsync(ulong guildId, bool enabled, int limit, int windowSec)
    {
        using var conn = await OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO guild_settings (guild_id, anti_spam_enabled, anti_spam_limit, anti_spam_window_sec)
            VALUES ($g, $e, $l, $w)
            ON CONFLICT(guild_id) DO UPDATE SET 
                anti_spam_enabled = $e, anti_spam_limit = $l, anti_spam_window_sec = $w";
        cmd.Parameters.AddWithValue("$g", guildId.ToString());
        cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$l", limit);
        cmd.Parameters.AddWithValue("$w", windowSec);
        await cmd.ExecuteNonQueryAsync();
    }
}

// ═══════════════════════════════════════════════════════════════
//  СОСТОЯНИЕ БОТА
// ═══════════════════════════════════════════════════════════════

public class BotState
{
    public ConcurrentDictionary<ulong, AngerState> Anger { get; } = new();
    public ConcurrentDictionary<ulong, List<ChatMessage>> History { get; } = new();
    public ConcurrentDictionary<ulong, VoiceClient> VoiceClients { get; } = new();
    public ConcurrentDictionary<ulong, Stream> VoiceStreams { get; } = new();
    public ConcurrentDictionary<ulong, CancellationTokenSource> SpeakCts { get; } = new();
    public ConcurrentDictionary<ulong, CancellationTokenSource> MusicCts { get; } = new();
    public ConcurrentDictionary<ulong, SemaphoreSlim> AudioPlaybackLocks { get; } = new();
    public ConcurrentDictionary<ulong, MusicQueue> MusicQueues { get; } = new();
    public ConcurrentDictionary<ulong, ConcurrentDictionary<ulong, Queue<DateTimeOffset>>> MessageTimestamps { get; } = new();
    public ConcurrentDictionary<ulong, PendingConfirmation> PendingConfirmations { get; } = new();
    public SemaphoreSlim LlmSemaphore { get; } = new(5);

    // Static regex patterns
    public static readonly Regex InsultRegex = new(
        @"\b(тупой|идиот|дебил|дурак|мразь|бесишь|дура|дебилка)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex EmojiRegex = new(
        @"<a?:(\w+):\d+>",
        RegexOptions.Compiled);

    public static readonly Regex YoutubeUrlRegex = new(
        @"^(https?://)?(www\.)?(youtube\.com|youtu\.be|music\.youtube\.com)/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex PlaylistUrlRegex = new(
        @"^(https?://)?(www\.)?(youtube\.com|music\.youtube\.com)/playlist\?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

// ─── Потокобезопасный уровень злости ───
public class AngerState
{
    private int _level;
    private DateTimeOffset _lastDecay = DateTimeOffset.UtcNow;
    private readonly object _lock = new();

    public int Level
    {
        get { lock (_lock) { Decay(); return _level; } }
    }

    public void Add(int amt)
    {
        lock (_lock)
        {
            Decay();
            _level = Math.Clamp(_level + amt, 0, 100);
            _lastDecay = DateTimeOffset.UtcNow;
        }
    }

    private void Decay()
    {
        var sec = (int)(DateTimeOffset.UtcNow - _lastDecay).TotalSeconds;
        if (sec >= 10)
        {
            _level = Math.Max(0, _level - sec / 10);
            _lastDecay = DateTimeOffset.UtcNow;
        }
    }

    public string PromptInstr => Level > 60
        ? " Ты в ярости, отвечай максимально резко и коротко."
        : Level > 30
            ? " Ты слегка раздражён, отвечай с сарказмом."
            : "";
}

// ═══════════════════════════════════════════════════════════════
//  МУЗЫКАЛЬНАЯ ОЧЕРЕДЬ
// ═══════════════════════════════════════════════════════════════

public record MusicTrack(string Title, string Url, string RequestedBy, TimeSpan? Duration = null);

public class MusicQueue
{
    private readonly ConcurrentQueue<MusicTrack> _queue = new();
    private readonly object _lock = new();

    public MusicTrack? CurrentTrack { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool Shuffle { get; set; }
    public bool Loop { get; set; }

    public void Enqueue(MusicTrack track) => _queue.Enqueue(track);

    public void EnqueueRange(IEnumerable<MusicTrack> tracks)
    {
        foreach (var t in tracks) _queue.Enqueue(t);
    }

    public MusicTrack? Dequeue()
    {
        if (_queue.TryDequeue(out var track))
        {
            CurrentTrack = track;
            IsPlaying = true;
            return track;
        }
        IsPlaying = false;
        CurrentTrack = null;
        return null;
    }

    public void Stop()
    {
        IsPlaying = false;
        CurrentTrack = null;
        lock (_lock) { while (_queue.TryDequeue(out _)) { } }
    }

    public void Skip()
    {
        CurrentTrack = null;
        IsPlaying = false;
    }

    public IReadOnlyList<MusicTrack> Peek(int count = 10)
    {
        return _queue.Take(count).ToList();
    }

    public int Count => _queue.Count;
}

// ─── Подтверждение действий ───
public record PendingConfirmation(
    ulong GuildId,
    ulong UserId,
    string ToolName,
    string Arguments,
    DateTimeOffset ExpiresAt);

// ═══════════════════════════════════════════════════════════════
//  ЗАГЛУШКА ДЛЯ ПОТОКА
// ═══════════════════════════════════════════════════════════════

public class NonClosingStreamWrapper : Stream
{
    private readonly Stream _inner;
    public NonClosingStreamWrapper(Stream inner) => _inner = inner;
    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _inner.ReadAsync(buffer, ct);
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => _inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.WriteAsync(buffer, offset, count, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _inner.WriteAsync(buffer, ct);
    protected override void Dispose(bool disposing) { }
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// ═══════════════════════════════════════════════════════════════
//  ОБРАБОТЧИК КНОПОК (ПОДТВЕРЖДЕНИЕ)
// ═══════════════════════════════════════════════════════════════

public class ConfirmationButtonHandler : IComponentInteractionCreateGatewayHandler
{
    private readonly ILogger<ConfirmationButtonHandler> _log;
    private readonly BotState _state;
    private readonly GatewayClient _client;

    public ConfirmationButtonHandler(ILogger<ConfirmationButtonHandler> log, BotState state, GatewayClient client)
    {
        _log = log; _state = state; _client = client;
    }

    public async ValueTask HandleAsync(ComponentInteraction interaction)
    {
        if (interaction.Data.CustomId.StartsWith("confirm_") || interaction.Data.CustomId.StartsWith("cancel_"))
        {
            var parts = interaction.Data.CustomId.Split('_');
            if (parts.Length < 2) return;

            var confirmId = parts[1];
            if (!_state.PendingConfirmations.TryRemove(confirmId, out var pending))
            {
                await interaction.Message.ModifyAsync(m => m.Content = "⏰ Подтверждение истекло.");
                return;
            }

            if (interaction.User.Id != pending.UserId)
            {
                await interaction.Message.ModifyAsync(m => m.Content = "❌ Это подтверждение не для тебя.");
                return;
            }

            if (parts[0] == "confirm")
            {
                await interaction.Message.ModifyAsync(m => m.Content = "✅ **Подтверждено. Выполняю...**");
                // Здесь нужно вызвать ExecuteToolAsync через MessageHandler
                // Для простоты отправим событие
                _log.LogInformation("Confirmed: {Tool} by {User}", pending.ToolName, pending.UserId);
            }
            else
            {
                await interaction.Message.ModifyAsync(m => m.Content = "❌ **Отменено.**");
            }
        }
    }
}

// ═══════════════════════════════════════════════════════════════
//  ОСНОВНОЙ ОБРАБОТЧИК СООБЩЕНИЙ
// ═══════════════════════════════════════════════════════════════

public class MessageHandler : IMessageCreateGatewayHandler
{
    private readonly ILogger<MessageHandler> _log;
    private readonly GatewayClient _client;
    private readonly HttpClient _http;
    private readonly LlmConfig _cfg;
    private readonly BotState _state;
    private readonly DatabaseService _db;

    public MessageHandler(ILogger<MessageHandler> log, GatewayClient client, HttpClient http,
                          LlmConfig cfg, BotState state, DatabaseService db)
    {
        _log = log; _client = client; _http = http; _cfg = cfg; _state = state; _db = db;
    }

    public async ValueTask HandleAsync(Message message)
    {
        if (message.Author.IsBot) return;
        if (string.IsNullOrWhiteSpace(message.Content) && message.Attachments.Count == 0) return;
        if (!message.GuildId.HasValue) return;

        var guildId = message.GuildId.Value;

        // ─── Чёрный список ───
        if (await _db.IsBlacklistedAsync(guildId, message.Author.Id))
        {
            try { await message.DeleteAsync(); } catch { }
            return;
        }

        // ─── Антиспам ───
        var (spamEnabled, spamLimit, spamWindow) = await _db.GetAntiSpamSettingsAsync(guildId);
        if (spamEnabled && await CheckSpamAsync(guildId, message.Author.Id, spamLimit, spamWindow))
        {
            try
            {
                await message.DeleteAsync();
                var warnMsg = await message.Channel.SendMessageAsync(
                    $"⚠️ <@{message.Author.Id}>, прекрати спамить или получишь таймаут.");
                _ = Task.Delay(5000).ContinueWith(_ => warnMsg.DeleteAsync().GetAwaiter().GetResult());
            }
            catch { }
            return;
        }

        // ─── Злость ───
        var anger = _state.Anger.GetOrAdd(guildId, _ => new AngerState());
        if (BotState.InsultRegex.IsMatch(message.Content ?? ""))
            anger.Add(20);

        // ─── Триггеры ───
        var mentioned = message.MentionedUsers?.Any(u => u.Id == _client.Id) ?? false;
        var repliedToBot = message.ReferencedMessage?.Author.Id == _client.Id;

        bool botIsInVoiceWithUser = false;
        if (message.Author is GuildUser guildUser)
        {
            var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
            if (guild != null && guild.VoiceStates.TryGetValue(guildUser.Id, out var userVoice) && userVoice.ChannelId.HasValue)
            {
                if (_state.VoiceClients.TryGetValue(guildId, out var vc) && vc.ChannelId == userVoice.ChannelId.Value)
                    botIsInVoiceWithUser = true;
            }
        }

        if (!mentioned && !repliedToBot && !botIsInVoiceWithUser) return;

        // ─── Реакция при получении ───
        try { await message.AddReactionAsync(new StandardEmoji("👀")); } catch { }

        await _state.LlmSemaphore.WaitAsync(TimeSpan.FromSeconds(30));
        RestMessage? statusMsg = null;
        try
        {
            statusMsg = await message.Channel.SendMessageAsync("📥 **Принял запрос... Изучаю.**");

            var prompt = message.Content
                ?.Replace($"<@{_client.Id}>", "")
                .Replace($"<@!{_client.Id}>", "")
                .Trim() ?? "";
            prompt = NormalizeCustomEmojis(prompt);

            var reply = await ProcessPromptAsync(prompt, message.Author.Username, guildId, message.Author.Id, statusMsg, message.Attachments);

            if (!string.IsNullOrWhiteSpace(reply))
            {
                if (reply.Length > 2000) reply = reply[..1997] + "...";
                await statusMsg.ModifyAsync(m => m.Content = reply);

                // ─── Сохраняем в историю ───
                SaveToHistory(guildId, prompt, reply);

                // ─── Реакция на ответ ───
                await AddSentimentReactionAsync(statusMsg, reply);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка LLM");
            if (statusMsg != null)
                await statusMsg.ModifyAsync(m => m.Content = $"❌ **Ошибка:** {ex.Message}");
        }
        finally
        {
            _state.LlmSemaphore.Release();
        }
    }

    // ─── Антиспам: скользящее окно ───
    private async Task<bool> CheckSpamAsync(ulong guildId, ulong userId, int limit, int windowSec)
    {
        var userTimestamps = _state.MessageTimestamps.GetOrAdd(guildId, _ => new ConcurrentDictionary<ulong, Queue<DateTimeOffset>>());
        var timestamps = userTimestamps.GetOrAdd(userId, _ => new Queue<DateTimeOffset>());

        lock (timestamps)
        {
            var now = DateTimeOffset.UtcNow;
            var windowStart = now.AddSeconds(-windowSec);

            while (timestamps.Count > 0 && timestamps.Peek() < windowStart)
                timestamps.Dequeue();

            timestamps.Enqueue(now);
            return timestamps.Count > limit;
        }
    }

    // ─── Сохранение истории ───
    private void SaveToHistory(ulong guildId, string userPrompt, string botReply)
    {
        var history = _state.History.GetOrAdd(guildId, _ => new List<ChatMessage>());
        lock (history)
        {
            history.Add(new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement(userPrompt) });
            history.Add(new ChatMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement(botReply) });
            while (history.Count > 20) history.RemoveAt(0);
        }
    }

    // ─── Реакции по настроению ───
    private async Task AddSentimentReactionAsync(RestMessage msg, string text)
    {
        try
        {
            if (text.Contains("😂") || text.Contains("хаха") || text.Contains("лол"))
                await msg.AddReactionAsync(new StandardEmoji("😂"));
            else if (text.Contains("грусть") || text.Contains("печаль") || text.Contains("😢"))
                await msg.AddReactionAsync(new StandardEmoji("😢"));
            else if (text.Contains("❤️") || text.Contains("люблю") || text.Contains("спасибо"))
                await msg.AddReactionAsync(new StandardEmoji("❤️"));
            else if (text.Contains("🔥") || text.Contains("круто") || text.Contains("огонь"))
                await msg.AddReactionAsync(new StandardEmoji("🔥"));
        }
        catch { }
    }

    private string NormalizeCustomEmojis(string text) => BotState.EmojiRegex.Replace(text, ":$1:");

    // ─── Определение языка ───
    private string DetectLanguage(string text)
    {
        var cyrillicCount = text.Count(c => c >= 'а' && c <= 'я' || c >= 'А' && c <= 'Я');
        var ratio = (double)cyrillicCount / Math.Max(text.Length, 1);
        return ratio > 0.3 ? "ru" : "en";
    }

    // ─── Логирование действий ───
    private async Task LogActionAsync(ulong guildId, string action, string details)
    {
        try
        {
            var logChannelId = await _db.GetLogChannelAsync(guildId);
            if (!logChannelId.HasValue) return;

            var embed = new EmbedBuilder()
                .WithTitle("📋 Лог действий бота")
                .WithDescription($"**Действие:** {action}\n**Детали:** {details}")
                .WithColor(new Color(0x3498DB))
                .WithTimestamp(DateTimeOffset.UtcNow)
                .Build();

            await _client.Rest.SendMessageAsync(logChannelId.Value, new MessageProperties { Embeds = new[] { embed } });
        }
        catch (Exception ex) { _log.LogWarning(ex, "Не удалось записать лог"); }
    }

    // ═══════════════════════════════════════════════════════════
    //  ОБРАБОТКА ПРОМПТА
    // ═══════════════════════════════════════════════════════════

    private async Task<string?> ProcessPromptAsync(string prompt, string authorName, ulong guildId,
        ulong userId, RestMessage statusMsg, IReadOnlyList<Attachment>? attachments = null)
    {
        var angerInstr = _state.Anger.TryGetValue(guildId, out var a) ? a.PromptInstr : "";
        var lang = await _db.GetLanguageAsync(guildId);
        var detectedLang = DetectLanguage(prompt);
        if (lang == "auto") lang = detectedLang;

        // ─── Контекст сервера ───
        var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
        var serverContext = "";
        if (guild != null)
        {
            serverContext = $" Сервер: {guild.Name}, участников: {guild.Users.Count}, создан: {guild.CreatedAt:dd.MM.yyyy}.";
        }

        // ─── Голосовые каналы ───
        var voiceContext = "";
        if (guild != null)
        {
            var voiceChannels = guild.Channels.Values
                .OfType<VoiceGuildChannel>()
                .Take(15)
                .Select(c => $"{c.Name} (id={c.Id})");
            var vcStr = string.Join(", ", voiceChannels);
            if (!string.IsNullOrEmpty(vcStr))
                voiceContext = $" Доступные голосовые каналы: {vcStr}.";
        }

        // ─── Долгосрочная память ───
        var memoryContext = "";
        var recentMemories = await _db.GetRecentMemoryAsync(guildId, 5);
        if (recentMemories.Count > 0)
        {
            memoryContext = " Из памяти сервера: " + string.Join("; ", recentMemories.Select(m => $"{m.Key}: {m.Value}")) + ".";
        }

        // ─── Музыкальный контекст ───
        var musicContext = "";
        if (_state.MusicQueues.TryGetValue(guildId, out var queue) && queue.CurrentTrack != null)
        {
            musicContext = $" Сейчас играет: {queue.CurrentTrack.Title} (запросил {queue.CurrentTrack.RequestedBy}). В очереди: {queue.Count} треков.";
        }

        var langInstruction = lang == "ru"
            ? "Отвечай на русском языке."
            : "Respond in English.";

        var systemMsg = new ChatMessage
        {
            Role = "system",
            Content = JsonSerializer.SerializeToElement(
                $"/no_think Ты HalluciNet, живой ИИ-бот в Discord. {langInstruction} " +
                "У тебя есть инструменты: `join_voice`, `leave_voice`, `speak_in_voice`, `play_music`, " +
                "`queue_music`, `skip_track`, `stop_music`, `set_volume`, `ban_user`, `mute_user`, `unban_user`, " +
                "`purge_messages`, `create_channel`, `delete_channel`, `set_slowmode`, `style_channel`, " +
                "`create_role`, `assign_role`, `pin_message`, `remember`, `recall`, `translate`. " +
                "Ты можешь отыгрывать любые роли и менять личность. " +
                "Если пользователь просит зайти в войс — вызывай `join_voice`. " +
                "Если пользователь просит выйти — вызывай `leave_voice`. " +
                "Если пользователь просит что-то сказать/озвучить — вызывай `speak_in_voice`. " +
                "Если пользователь просит включить музыку/трек/песню — вызывай `play_music`. " +
                "Если пользователь просит запомнить что-то — вызывай `remember`. " +
                "Если пользователь просит вспомнить — вызывай `recall`. " +
                "Если пользователь просит перевести — вызывай `translate`. " +
                "НЕ выводи в чат сырой JSON-код. Используй системные вызовы функций. " +
                angerInstr + serverContext + voiceContext + memoryContext + musicContext)
        };

        var messages = new List<ChatMessage> { systemMsg };
        if (_state.History.TryGetValue(guildId, out var hist))
        {
            lock (hist) { messages.AddRange(hist.TakeLast(6)); }
        }

        if (attachments != null && attachments.Count > 0)
        {
            await statusMsg.ModifyAsync(m => m.Content = "🖼️ **Смотрю картинки и сжимаю их...**");
            var contentParts = await BuildUserContentAsync($"{authorName}: {prompt}", attachments);
            messages.Add(new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement(contentParts) });
        }
        else
        {
            messages.Add(new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement($"{authorName}: {prompt}") });
        }

        await statusMsg.ModifyAsync(m => m.Content = "🧠 **Думаю над ответом...**");

        var payload = new { model = _cfg.Model, messages, temperature = 0.5, max_tokens = 1024, tools = BuildTools(), tool_choice = "auto" };
        string? rawJson;
        try
        {
            using var llmCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var resp = await _http.PostAsJsonAsync(_cfg.Url, payload, llmCts.Token);
            resp.EnsureSuccessStatusCode();
            rawJson = await resp.Content.ReadAsStringAsync(llmCts.Token);
        }
        catch (Exception ex) { return $"❌ Ошибка сети LLM: {ex.Message}"; }

        LlmResponse? result;
        try
        {
            result = JsonSerializer.Deserialize<LlmResponse>(rawJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex) { return $"❌ Ошибка парсинга JSON: {ex.Message}"; }

        var choice = result?.Choices?[0];
        if (choice == null) return "❌ Модель вернула пустой ответ.";

        if (choice.FinishReason == "length")
        {
            if (choice.Message.ToolCalls == null || choice.Message.ToolCalls.Count == 0)
                return "⚠️ Модель слишком долго думала. Попробуй ещё раз.";
        }

        var assistantMsg = choice.Message;
        if (assistantMsg.ToolCalls == null || assistantMsg.ToolCalls.Count == 0)
        {
            var parsed = ParseRawToolCalls(assistantMsg.Content?.ToString());
            if (parsed.Count > 0)
                assistantMsg = assistantMsg with { ToolCalls = parsed, Content = null };
        }

        // ─── Цепочки вызовов: обрабатываем ВСЕ инструменты ───
        if (assistantMsg.ToolCalls is { Count: > 0 })
        {
            var hasVoiceCommand = false;
            foreach (var call in assistantMsg.ToolCalls)
            {
                if (call.Function.Name is "speak_in_voice" or "join_voice" or "leave_voice" or "play_music")
                    hasVoiceCommand = true;
            }

            if (hasVoiceCommand)
            {
                // Для голосовых команд выполняем только первую голосовую
                var voiceCall = assistantMsg.ToolCalls.First(c =>
                    c.Function.Name is "speak_in_voice" or "join_voice" or "leave_voice" or "play_music");
                var toolRes = await ExecuteToolAsync(voiceCall.Function.Name, voiceCall.Function.Arguments, guildId, userId, statusMsg);
                if (toolRes.StartsWith("Ошибка")) return toolRes;
                return null;
            }

            // Для остальных — выполняем все последовательно
            foreach (var call in assistantMsg.ToolCalls)
            {
                await statusMsg.ModifyAsync(m => m.Content = $"🛠️ **Выполняю:** `{call.Function.Name}`...");
                var toolRes = await ExecuteToolAsync(call.Function.Name, call.Function.Arguments, guildId, userId, statusMsg);
                messages.Add(new ChatMessage { Role = "tool", Content = JsonSerializer.SerializeToElement(toolRes), ToolCallId = call.Id });
            }

            // Второй вызов для итогового ответа
            await statusMsg.ModifyAsync(m => m.Content = "💭 **Формулирую итоговый ответ...**");
            var payload2 = new { model = _cfg.Model, messages, temperature = 0.5, max_tokens = 1024 };
            var resp2 = await _http.PostAsJsonAsync(_cfg.Url, payload2);
            var res2 = await resp2.Content.ReadFromJsonAsync<LlmResponse>();
            var finalText = res2?.Choices?[0].Message.Content?.ToString() ?? "";
            return string.IsNullOrWhiteSpace(finalText) ? null : finalText;
        }

        var textReply = assistantMsg.Content?.ToString() ?? "";
        return string.IsNullOrWhiteSpace(textReply) ? null : textReply;
    }

    private async Task<List<object>> BuildUserContentAsync(string text, IReadOnlyList<Attachment> attachments)
    {
        var content = new List<object> { new { type = "text", text } };
        int imgCount = 0;
        foreach (var att in attachments)
        {
            if (imgCount >= 3) break;
            var ct = att.ContentType ?? "";
            if (!ct.StartsWith("image/")) continue;
            try
            {
                var bytes = await _http.GetByteArrayAsync(att.Url);
                bytes = await CompressImageAsync(bytes);
                var base64 = Convert.ToBase64String(bytes);
                content.Add(new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{base64}" } });
                imgCount++;
            }
            catch (Exception ex) { _log.LogWarning(ex, "Не удалось обработать картинку"); }
        }
        return content;
    }

    private async Task<byte[]> CompressImageAsync(byte[] originalBytes)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = "-hide_banner -loglevel error -i pipe:0 -vf \"scale='min(1024,iw)':-1\" -f image2pipe -vcodec mjpeg -q:v 3 pipe:1",
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        Process? proc = null;
        try
        {
            proc = Process.Start(psi)!;
            var writeTask = Task.Run(async () =>
            {
                await proc.StandardInput.BaseStream.WriteAsync(originalBytes);
                proc.StandardInput.Close();
            });
            using var ms = new MemoryStream();
            await proc.StandardOutput.BaseStream.CopyToAsync(ms);
            await writeTask;
            await proc.WaitForExitAsync();
            return ms.Length > 0 ? ms.ToArray() : originalBytes;
        }
        finally
        {
            try { proc?.Kill(entireProcessTree: true); proc?.Dispose(); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════
    //  ИНСТРУМЕНТЫ
    // ═══════════════════════════════════════════════════════════

    private object[] BuildTools() => new object[]
    {
        new { type = "function", function = new { name = "ban_user", description = "Банит пользователя", parameters = new { type = "object", properties = new { user_id = new { type = "string" } }, required = new[] { "user_id" } } } },
        new { type = "function", function = new { name = "unban_user", description = "Разбанивает пользователя", parameters = new { type = "object", properties = new { user_id = new { type = "string" } }, required = new[] { "user_id" } } } },
        new { type = "function", function = new { name = "mute_user", description = "Выдает таймаут пользователю", parameters = new { type = "object", properties = new { user_id = new { type = "string" }, minutes = new { type = "integer" } }, required = new[] { "user_id", "minutes" } } } },
        new { type = "function", function = new { name = "purge_messages", description = "Удаляет последние N сообщений (макс 100)", parameters = new { type = "object", properties = new { count = new { type = "integer" } }, required = new[] { "count" } } } },
        new { type = "function", function = new { name = "set_slowmode", description = "Устанавливает медленный режим", parameters = new { type = "object", properties = new { seconds = new { type = "integer" } }, required = new[] { "seconds" } } } },
        new { type = "function", function = new { name = "create_channel", description = "Создает текстовый канал", parameters = new { type = "object", properties = new { name = new { type = "string" } }, required = new[] { "name" } } } },
        new { type = "function", function = new { name = "delete_channel", description = "Удаляет канал по точному имени", parameters = new { type = "object", properties = new { name = new { type = "string" } }, required = new[] { "name" } } } },
        new { type = "function", function = new { name = "style_channel", description = "Стилизует текущий канал", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "create_role", description = "Создает новую роль", parameters = new { type = "object", properties = new { name = new { type = "string" }, color_hex = new { type = "string" } }, required = new[] { "name" } } } },
        new { type = "function", function = new { name = "assign_role", description = "Выдает роль пользователю", parameters = new { type = "object", properties = new { user_id = new { type = "string" }, role_name = new { type = "string" } }, required = new[] { "user_id", "role_name" } } } },
        new { type = "function", function = new { name = "pin_message", description = "Закрепляет последнее сообщение", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "join_voice", description = "Заходит в голосовой канал пользователя", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "leave_voice", description = "Выходит из голосового канала", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "speak_in_voice", description = "Озвучивает текст", parameters = new { type = "object", properties = new { text = new { type = "string" } }, required = new[] { "text" } } } },
        new { type = "function", function = new { name = "play_music", description = "Включает музыку по названию или ссылке", parameters = new { type = "object", properties = new { query = new { type = "string" } }, required = new[] { "query" } } } },
        new { type = "function", function = new { name = "queue_music", description = "Добавляет трек в очередь", parameters = new { type = "object", properties = new { query = new { type = "string" } }, required = new[] { "query" } } } },
        new { type = "function", function = new { name = "skip_track", description = "Пропускает текущий трек", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "stop_music", description = "Останавливает музыку полностью", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
        new { type = "function", function = new { name = "set_volume", description = "Устанавливает громкость (0.0 - 2.0)", parameters = new { type = "object", properties = new { volume = new { type = "number" } }, required = new[] { "volume" } } } },
        new { type = "function", function = new { name = "remember", description = "Запоминает факт для сервера", parameters = new { type = "object", properties = new { key = new { type = "string" }, value = new { type = "string" } }, required = new[] { "key", "value" } } } },
        new { type = "function", function = new { name = "recall", description = "Вспоминает информацию по запросу", parameters = new { type = "object", properties = new { query = new { type = "string" } }, required = new[] { "query" } } } },
        new { type = "function", function = new { name = "translate", description = "Переводит текст", parameters = new { type = "object", properties = new { text = new { type = "string" }, target_lang = new { type = "string" } }, required = new[] { "text", "target_lang" } } } }
    };

    private bool HasGuildPermission(Guild guild, ulong userId, Permissions required)
    {
        if (guild.OwnerId == userId) return true;
        if (!guild.Users.TryGetValue(userId, out var member)) return false;
        var perms = guild.EveryoneRole.Permissions;
        foreach (var roleId in member.RoleIds)
        {
            if (guild.Roles.TryGetValue(roleId, out var role))
                perms |= role.Permissions;
        }
        return perms.HasFlag(Permissions.Administrator) || perms.HasFlag(required);
    }

    private string? GetJsonString(JsonElement root, string propName)
    {
        if (root.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String) return el.GetString();
        if (root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(propName, out var argEl) && argEl.ValueKind == JsonValueKind.String)
            return argEl.GetString();
        return null;
    }

    private int? GetJsonInt(JsonElement root, string propName)
    {
        if (root.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)) return v;
        if (root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(propName, out var argEl) && argEl.ValueKind == JsonValueKind.Number && argEl.TryGetInt32(out var v2))
            return v2;
        return null;
    }

    private double? GetJsonDouble(JsonElement root, string propName)
    {
        if (root.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v)) return v;
        return null;
    }

    // ═══════════════════════════════════════════════════════════
    //  ВЫПОЛНЕНИЕ ИНСТРУМЕНТОВ
    // ═══════════════════════════════════════════════════════════

    private async Task<string> ExecuteToolAsync(string name, string args, ulong guildId, ulong userId, RestMessage statusMsg)
    {
        var requiredPerm = name switch
        {
            "ban_user" or "unban_user" => Permissions.BanUsers,
            "mute_user" => Permissions.ModerateUsers,
            "purge_messages" or "pin_message" => Permissions.ManageMessages,
            "set_slowmode" or "create_channel" or "delete_channel" or "style_channel" => Permissions.ManageChannels,
            "create_role" or "assign_role" => Permissions.ManageRoles,
            _ => (Permissions?)null
        };

        if (requiredPerm.HasValue)
        {
            var reqGuild = _client.Cache.Guilds.GetValueOrDefault(guildId);
            if (reqGuild == null || !HasGuildPermission(reqGuild, userId, requiredPerm.Value))
                return $"Ошибка: у тебя нет прав на '{name}'.";
        }

        using var doc = JsonDocument.Parse(args);
        var root = doc.RootElement;

        try
        {
            // ─── Деструктивные действия с подтверждением ───
            if (name is "ban_user" or "delete_channel")
            {
                var confirmId = Guid.NewGuid().ToString("N")[..8];
                _state.PendingConfirmations[confirmId] = new PendingConfirmation(guildId, userId, name, args, DateTimeOffset.UtcNow.AddMinutes(2));

                var buttons = new List<ButtonBuilder>
                {
                    new(ButtonStyle.Success, "✅ Подтвердить", $"confirm_{confirmId}"),
                    new(ButtonStyle.Danger, "❌ Отмена", $"cancel_{confirmId}")
                };

                var targetDesc = name == "ban_user"
                    ? $"Забанить пользователя {GetJsonString(root, "user_id")}"
                    : $"Удалить канал '{GetJsonString(root, "name")}'";

                await statusMsg.ModifyAsync(m =>
                {
                    m.Content = $"⚠️ **Подтверждение:** {targetDesc}\nНажми кнопку:";
                    m.Components = new List<ActionRowBuilder> { new ActionRowBuilder(buttons) };
                });

                // Ждём подтверждения (упрощённо — через задержку и проверку)
                await Task.Delay(2000);
                if (!_state.PendingConfirmations.TryRemove(confirmId, out _))
                {
                    // Было подтверждено или отменено через кнопку
                    return "OK_CONFIRMED";
                }
                return "Ожидание подтверждения...";
            }

            if (name == "ban_user")
            {
                var targetId = ulong.Parse(GetJsonString(root, "user_id")!);
                if (targetId == _client.Id) return "Ошибка: нельзя забанить бота.";
                var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
                if (guild?.OwnerId == targetId) return "Ошибка: нельзя забанить владельца.";

                await _client.Rest.BanGuildUserAsync(guildId, targetId, deleteMessageSeconds: 3600);
                await LogActionAsync(guildId, "BAN", $"Пользователь {targetId} забанен (запрос от {userId})");
                return "Пользователь забанен.";
            }

            if (name == "unban_user")
            {
                var targetId = ulong.Parse(GetJsonString(root, "user_id")!);
                await _client.Rest.UnbanGuildUserAsync(guildId, targetId);
                await LogActionAsync(guildId, "UNBAN", $"Пользователь {targetId} разбанен");
                return "Пользователь разбанен.";
            }

            if (name == "mute_user")
            {
                var targetId = ulong.Parse(GetJsonString(root, "user_id")!);
                var mins = Math.Clamp(GetJsonInt(root, "minutes") ?? 60, 1, 40320);
                await _client.Rest.ModifyGuildUserAsync(guildId, targetId, u => u.TimeOutUntil = DateTimeOffset.UtcNow.AddMinutes(mins));
                await LogActionAsync(guildId, "MUTE", $"Пользователь {targetId} замучен на {mins} мин");
                return $"Пользователь замучен на {mins} минут.";
            }

            if (name == "purge_messages")
            {
                var count = Math.Clamp(GetJsonInt(root, "count") ?? 10, 1, 100);
                var pagination = new PaginationProperties<ulong> { BatchSize = count };
                var msgs = await _client.Rest.GetMessagesAsync(statusMsg.ChannelId, pagination).Take(count).ToListAsync();
                var ids = msgs.Select(m => m.Id).ToList();
                if (ids.Count > 0) await _client.Rest.DeleteMessagesAsync(statusMsg.ChannelId, ids);
                await LogActionAsync(guildId, "PURGE", $"Удалено {ids.Count} сообщений в канале {statusMsg.ChannelId}");
                return $"Удалено {ids.Count} сообщений.";
            }

            if (name == "set_slowmode")
            {
                var secs = Math.Clamp(GetJsonInt(root, "seconds") ?? 0, 0, 21600);
                await _client.Rest.ModifyGuildChannelAsync(statusMsg.ChannelId, opts => opts.Slowmode = secs);
                await LogActionAsync(guildId, "SLOWMODE", $"Установлен слоумод {secs} сек");
                return secs == 0 ? "Слоумод выключен." : $"Слоумод {secs} сек.";
            }

            if (name == "create_channel")
            {
                var chName = GetJsonString(root, "name")!.Trim().Replace(" ", "-").ToLowerInvariant();
                var ch = await _client.Rest.CreateGuildChannelAsync(guildId, new GuildChannelProperties(chName, ChannelType.TextGuildChannel));
                await LogActionAsync(guildId, "CREATE_CHANNEL", $"Создан канал {ch.Name}");
                return $"Создан канал {ch.Name}.";
            }

            if (name == "delete_channel")
            {
                var chName = GetJsonString(root, "name")!;
                var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
                var target = guild?.Channels.Values.FirstOrDefault(c =>
                    string.Equals(c.Name, chName, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    await _client.Rest.DeleteChannelAsync(target.Id);
                    await LogActionAsync(guildId, "DELETE_CHANNEL", $"Удалён канал {target.Name}");
                    return $"Канал {target.Name} удалён.";
                }
                return "Канал не найден. Укажи точное имя.";
            }

            if (name == "style_channel")
            {
                var current = _client.Cache.Guilds.GetValueOrDefault(guildId)?.Channels.GetValueOrDefault(statusMsg.ChannelId);
                if (current != null)
                {
                    var cleaned = current.Name.Replace("▣", "").Replace("◤", "").Replace("◢", "").Trim('-');
                    var styled = $"▣-◤{cleaned}◢-▣";
                    await _client.Rest.ModifyGuildChannelAsync(statusMsg.ChannelId, opts => opts.Name = styled);
                    await LogActionAsync(guildId, "STYLE_CHANNEL", $"Канал стилизован в {styled}");
                    return $"Канал стилизован в {styled}.";
                }
                return "Ошибка стилизации.";
            }

            if (name == "create_role")
            {
                var roleName = GetJsonString(root, "name")!;
                var hex = GetJsonString(root, "color_hex") ?? "99AAB5";
                var color = int.Parse(hex.Replace("#", ""), System.Globalization.NumberStyles.HexNumber);
                var role = await _client.Rest.CreateGuildRoleAsync(guildId, new RoleProperties { Name = roleName, Colors = new RoleColorsProperties(new Color(color)) });
                await LogActionAsync(guildId, "CREATE_ROLE", $"Создана роль {role.Name}");
                return $"Создана роль {role.Name}.";
            }

            if (name == "assign_role")
            {
                var targetId = ulong.Parse(GetJsonString(root, "user_id")!);
                var roleName = GetJsonString(root, "role_name")!;
                var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
                var role = guild?.Roles.Values.FirstOrDefault(r =>
                    string.Equals(r.Name, roleName, StringComparison.OrdinalIgnoreCase));
                if (role != null)
                {
                    await _client.Rest.AddGuildUserRoleAsync(guildId, targetId, role.Id);
                    await LogActionAsync(guildId, "ASSIGN_ROLE", $"Роль {role.Name} выдана {targetId}");
                    return $"Выдана роль {role.Name}.";
                }
                return "Роль не найдена. Укажи точное имя.";
            }

            if (name == "pin_message")
            {
                var pagination = new PaginationProperties<ulong> { BatchSize = 2 };
                var msgs = await _client.Rest.GetMessagesAsync(statusMsg.ChannelId, pagination).Take(2).ToListAsync();
                var lastMsg = msgs.FirstOrDefault(m => m.Id != statusMsg.Id);
                if (lastMsg != null)
                {
                    await _client.Rest.PinMessageAsync(statusMsg.ChannelId, lastMsg.Id);
                    return "Сообщение закреплено.";
                }
                return "Нет сообщений для закрепления.";
            }

            if (name == "remember")
            {
                var key = GetJsonString(root, "key")!;
                var value = GetJsonString(root, "value")!;
                await _db.AddMemoryAsync(guildId, key, value);
                await LogActionAsync(guildId, "MEMORY", $"Запомнено: {key} = {value}");
                return $"Запомнил: **{key}** = {value}";
            }

            if (name == "recall")
            {
                var query = GetJsonString(root, "query")!;
                var results = await _db.SearchMemoryAsync(guildId, query);
                if (results.Count == 0) return "Ничего не нашёл в памяти.";
                var response = string.Join("\n", results.Select(r => $"**{r.Key}:** {r.Value}"));
                return $"Из памяти сервера:\n{response}";
            }

            if (name == "translate")
            {
                var text = GetJsonString(root, "text")!;
                var targetLang = GetJsonString(root, "target_lang") ?? "en";
                // Используем LLM для перевода
                var translatePrompt = new[]
                {
                    new ChatMessage { Role = "system", Content = JsonSerializer.SerializeToElement($"You are a translator. Translate the following text to {targetLang}. Output ONLY the translation, nothing else.") },
                    new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement(text) }
                };
                var payload = new { model = _cfg.Model, messages = translatePrompt, temperature = 0.1, max_tokens = 1024 };
                var resp = await _http.PostAsJsonAsync(_cfg.Url, payload);
                var res = await resp.Content.ReadFromJsonAsync<LlmResponse>();
                var translated = res?.Choices?[0].Message.Content?.ToString() ?? text;
                return $"Перевод ({targetLang}): {translated}";
            }

            // ─── Голосовые инструменты ───
            if (name == "join_voice")
            {
                ulong? channelId = null;
                var guild = _client.Cache.Guilds.GetValueOrDefault(guildId);
                if (guild != null && guild.VoiceStates.TryGetValue(userId, out var vState))
                    channelId = vState.ChannelId;

                if (_state.VoiceClients.TryGetValue(guildId, out var existingVc))
                {
                    if (channelId != null && existingVc.ChannelId == channelId.Value)
                    {
                        await statusMsg.ModifyAsync(m => m.Content = "✅ **Я уже в этом голосовом канале.**");
                        return "OK";
                    }
                    CancelAudio(guildId);
                    if (_state.VoiceStreams.TryRemove(guildId, out var vs)) { try { await vs.DisposeAsync(); } catch { } }
                    if (_state.VoiceClients.TryRemove(guildId, out var vcToLeave)) { await vcToLeave.CloseAsync(); }
                }

                if (channelId == null) return "Ошибка: ты не в голосовом канале.";

                await statusMsg.ModifyAsync(m => m.Content = "🔌 **Подключаюсь...**");
                var voiceClient = await _client.JoinVoiceChannelAsync(guildId, channelId.Value);
                await voiceClient.StartAsync();
                await voiceClient.EnterSpeakingStateAsync(new SpeakingProperties(SpeakingFlags.Microphone));
                var voiceStream = voiceClient.CreateVoiceStream();
                _state.VoiceClients[guildId] = voiceClient;
                _state.VoiceStreams[guildId] = voiceStream;
                _state.MusicQueues.GetOrAdd(guildId, _ => new MusicQueue());
                await statusMsg.ModifyAsync(m => m.Content = "✅ **Подключился к войсу.**");
                return "OK";
            }

            if (name == "leave_voice")
            {
                var lvGuild = _client.Cache.Guilds.GetValueOrDefault(guildId);
                if (lvGuild == null
                    || !lvGuild.VoiceStates.TryGetValue(userId, out var lvState)
                    || !lvState.ChannelId.HasValue
                    || !_state.VoiceClients.TryGetValue(guildId, out var lvVc)
                    || lvVc.ChannelId != lvState.ChannelId.Value)
                    return "Ошибка: ты не в том войсе, где я.";

                CancelAudio(guildId);
                if (_state.MusicQueues.TryGetValue(guildId, out var q)) q.Stop();
                if (_state.VoiceStreams.TryRemove(guildId, out var vs)) { try { await vs.DisposeAsync(); } catch { } }
                if (_state.VoiceClients.TryRemove(guildId, out var vc)) { await vc.CloseAsync(); }
                await statusMsg.ModifyAsync(m => m.Content = "✅ **Вышел из войса.**");
                return "OK";
            }

            if (name == "speak_in_voice")
            {
                var text = GetJsonString(root, "text");
                if (string.IsNullOrEmpty(text)) return "Ошибка: пустой текст.";
                await SpeakAsync(guildId, text, statusMsg);
                return "OK";
            }

            if (name == "play_music")
            {
                var query = GetJsonString(root, "query");
                if (string.IsNullOrEmpty(query)) return "Ошибка: пустой запрос.";
                await PlayMusicAsync(guildId, query, userId, statusMsg);
                return "OK";
            }

            if (name == "queue_music")
            {
                var query = GetJsonString(root, "query");
                if (string.IsNullOrEmpty(query)) return "Ошибка: пустой запрос.";
                await QueueMusicAsync(guildId, query, userId, statusMsg);
                return "OK";
            }

            if (name == "skip_track")
            {
                if (_state.MusicQueues.TryGetValue(guildId, out var queue))
                {
                    queue.Skip();
                    if (_state.MusicCts.TryGetValue(guildId, out var cts)) cts.Cancel();
                    return "Трек пропущен.";
                }
                return "Музыка не играет.";
            }

            if (name == "stop_music")
            {
                CancelAudio(guildId);
                if (_state.MusicQueues.TryGetValue(guildId, out var queue)) queue.Stop();
                await statusMsg.ModifyAsync(m => m.Content = "🛑 **Музыка остановлена.**");
                return "Музыка остановлена.";
            }

            if (name == "set_volume")
            {
                var vol = Math.Clamp(GetJsonDouble(root, "volume") ?? 1.0, 0.0, 2.0);
                await _db.SetVolumeAsync(guildId, vol);
                await statusMsg.ModifyAsync(m => m.Content = $"🔊 **Громкость:** {vol * 100:F0}%");
                return $"Громкость установлена на {vol * 100:F0}%.";
            }
        }
        catch (Exception ex) { return "Ошибка: " + ex.Message; }

        return "Неизвестный инструмент.";
    }

    private void CancelAudio(ulong guildId)
    {
        if (_state.SpeakCts.TryRemove(guildId, out var sCts)) { sCts.Cancel(); sCts.Dispose(); }
        if (_state.MusicCts.TryRemove(guildId, out var mCts)) { mCts.Cancel(); mCts.Dispose(); }
    }

    // ═══════════════════════════════════════════════════════════
    //  ОЗВУЧКА
    // ═══════════════════════════════════════════════════════════

    private async Task SpeakAsync(ulong guildId, string text, RestMessage statusMsg)
    {
        if (!_state.VoiceStreams.TryGetValue(guildId, out var voiceStream) || !_state.VoiceClients.ContainsKey(guildId))
        {
            await statusMsg.ModifyAsync(m => m.Content = "❌ **Ошибка:** Сначала зайдите в войс.");
            return;
        }

        if (_state.MusicCts.TryRemove(guildId, out var musicCts)) { musicCts.Cancel(); musicCts.Dispose(); }
        var audioLock = _state.AudioPlaybackLocks.GetOrAdd(guildId, _ => new SemaphoreSlim(1, 1));
        await audioLock.WaitAsync();

        if (_state.SpeakCts.TryRemove(guildId, out var oldCts)) { oldCts.Cancel(); oldCts.Dispose(); }
        var cts = new CancellationTokenSource();
        _state.SpeakCts[guildId] = cts;

        Process? proc = null;
        try
        {
            await statusMsg.ModifyAsync(m => m.Content = "🎙️ **Генерирую голос (TTS)...**");
            using var ttsTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            ttsTimeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            var ttsBody = new { model = _cfg.TtsModel, voice = _cfg.TtsVoice, input = text };
            var ttsResp = await _http.PostAsJsonAsync(_cfg.TtsUrl, ttsBody, ttsTimeoutCts.Token);

            if (!ttsResp.IsSuccessStatusCode)
            {
                var errBody = await ttsResp.Content.ReadAsStringAsync(ttsTimeoutCts.Token);
                await statusMsg.ModifyAsync(m => m.Content = $"❌ **Ошибка TTS ({(int)ttsResp.StatusCode}):** {errBody}");
                return;
            }

            var audioBytes = await ttsResp.Content.ReadAsByteArrayAsync(ttsTimeoutCts.Token);
            var volume = await _db.GetVolumeAsync(guildId);

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-hide_banner -loglevel error -i pipe:0 -af \"volume={volume}\" -f s16le -ar 48000 -ac 2 pipe:1",
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            proc = Process.Start(psi)!;

            await statusMsg.ModifyAsync(m => m.Content = "🔊 **Говорю в войсе...**");
            using var opusStream = new OpusEncodeStream(new NonClosingStreamWrapper(voiceStream), PcmFormat.Short, VoiceChannels.Stereo, OpusApplication.Audio);

            var copyTask = Task.Run(async () =>
            {
                var buf = new byte[8192]; int n;
                while ((n = await proc.StandardOutput.BaseStream.ReadAsync(buf, cts.Token)) > 0)
                    await opusStream.WriteAsync(buf.AsMemory(0, n), cts.Token);
                await opusStream.FlushAsync(cts.Token);
            }, cts.Token);

            await proc.StandardInput.BaseStream.WriteAsync(audioBytes, cts.Token);
            proc.StandardInput.Close();
            await copyTask;
            await proc.WaitForExitAsync(cts.Token);
            await statusMsg.ModifyAsync(m => m.Content = "✅ **Готово! Текст озвучен.**");
        }
        catch (OperationCanceledException)
        {
            await statusMsg.ModifyAsync(m => m.Content = "🛑 **Озвучка прервана.**");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка при озвучке");
            await statusMsg.ModifyAsync(m => m.Content = $"❌ **Ошибка озвучки:** {ex.Message}");
        }
        finally
        {
            try { proc?.Kill(entireProcessTree: true); proc?.Dispose(); } catch { }
            audioLock.Release();
        }
    }

    // ═══════════════════════════════════════════════════════════
    //  МУЗЫКА
    // ═══════════════════════════════════════════════════════════

    private async Task PlayMusicAsync(ulong guildId, string query, ulong userId, RestMessage statusMsg)
    {
        if (!_state.VoiceStreams.TryGetValue(guildId, out _) || !_state.VoiceClients.ContainsKey(guildId))
        {
            await statusMsg.ModifyAsync(m => m.Content = "❌ **Ошибка:** Сначала зайдите в войс.");
            return;
        }

        var queue = _state.MusicQueues.GetOrAdd(guildId, _ => new MusicQueue());
        var userName = _client.Cache.Guilds.GetValueOrDefault(guildId)?.Users.GetValueOrDefault(userId)?.Username ?? "Unknown";

        // Проверяем, плейлист ли это
        if (BotState.PlaylistUrlRegex.IsMatch(query))
        {
            await statusMsg.ModifyAsync(m => m.Content = "📋 **Загружаю плейлист...**");
            var tracks = await GetPlaylistTracksAsync(query, userName);
            if (tracks.Count == 0)
            {
                await statusMsg.ModifyAsync(m => m.Content = "❌ Не удалось загрузить плейлист.");
                return;
            }
            queue.EnqueueRange(tracks);
            await statusMsg.ModifyAsync(m => m.Content = $"✅ **Добавлено {tracks.Count} треков в очередь.**");
            await LogActionAsync(guildId, "PLAYLIST", $"Загружен плейлист: {tracks.Count} треков");

            // Начинаем воспроизведение если ничего не играет
            if (!queue.IsPlaying)
                _ = PlayNextAsync(guildId, statusMsg);
            return;
        }

        // Одиночный трек
        var track = await ResolveTrackAsync(query, userName);
        if (track == null)
        {
            await statusMsg.ModifyAsync(m => m.Content = "❌ Не удалось найти трек.");
            return;
        }

        queue.Enqueue(track);
        if (!queue.IsPlaying)
            _ = PlayNextAsync(guildId, statusMsg);
        else
            await statusMsg.ModifyAsync(m => m.Content = $"➕ **Добавлено в очередь:** {track.Title} (позиция {queue.Count + 1})");
    }

    private async Task QueueMusicAsync(ulong guildId, string query, ulong userId, RestMessage statusMsg)
    {
        var queue = _state.MusicQueues.GetOrAdd(guildId, _ => new MusicQueue());
        var userName = _client.Cache.Guilds.GetValueOrDefault(guildId)?.Users.GetValueOrDefault(userId)?.Username ?? "Unknown";
        var track = await ResolveTrackAsync(query, userName);
        if (track == null)
        {
            await statusMsg.ModifyAsync(m => m.Content = "❌ Не удалось найти трек.");
            return;
        }
        queue.Enqueue(track);
        await statusMsg.ModifyAsync(m => m.Content = $"➕ **В очередь:** {track.Title} (позиция {queue.Count + 1})");
    }

    private async Task<MusicTrack?> ResolveTrackAsync(string query, string requestedBy)
    {
        string ytdlpArgs;
        bool isUrl = BotState.YoutubeUrlRegex.IsMatch(query);

        if (isUrl)
        {
            if (query.Contains("\"") || query.Contains("&") || query.Contains("|") || query.Contains("`"))
                return null;
            ytdlpArgs = $"-f bestaudio --no-playlist --no-warnings --get-title --get-url \"{query}\"";
        }
        else
        {
            var safeQuery = query.Replace("\"", "").Replace("'", "").Replace("`", "");
            ytdlpArgs = $"-f bestaudio --no-playlist --no-warnings --get-title --get-url \"ytsearch1:{safeQuery}\"";
        }

        var psi = new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = ytdlpArgs,
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await proc.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException) { proc.Kill(true); return null; }

        var output = stdoutTask.Result;
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return null;

        var lines = output.Trim().Split('\n');
        var title = lines.Length > 0 ? lines[0].Trim() : query;
        var url = lines.Length > 1 ? lines[1].Trim() : lines[0].Trim();

        return new MusicTrack(title, url, requestedBy);
    }

    private async Task<List<MusicTrack>> GetPlaylistTracksAsync(string playlistUrl, string requestedBy)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "yt-dlp",
            Arguments = $"-f bestaudio --no-warnings --get-title --get-url --playlist-items 1-20 \"{playlistUrl}\"",
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await proc.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException) { proc.Kill(true); return new List<MusicTrack>(); }

        var output = stdoutTask.Result;
        if (proc.ExitCode != 0) return new List<MusicTrack>();

        var lines = output.Trim().Split('\n');
        var tracks = new List<MusicTrack>();
        for (int i = 0; i < lines.Length - 1; i += 2)
        {
            var title = lines[i].Trim();
            var url = lines[i + 1].Trim();
            if (!string.IsNullOrEmpty(url))
                tracks.Add(new MusicTrack(title, url, requestedBy));
        }
        return tracks;
    }

    private async Task PlayNextAsync(ulong guildId, RestMessage statusMsg)
    {
        if (!_state.MusicQueues.TryGetValue(guildId, out var queue)) return;

        var nextTrack = queue.Dequeue();
        if (nextTrack == null)
        {
            await statusMsg.ModifyAsync(m => m.Content = "✅ **Очередь пуста. Музыка остановлена.**");
            return;
        }

        await PlayTrackAsync(guildId, nextTrack, statusMsg);

        // После завершения — следующий трек
        if (queue.Loop && nextTrack != null) queue.Enqueue(nextTrack);
        if (queue.Count > 0 || queue.IsPlaying)
            await PlayNextAsync(guildId, statusMsg);
    }

    private async Task PlayTrackAsync(ulong guildId, MusicTrack track, RestMessage statusMsg)
    {
        if (!_state.VoiceStreams.TryGetValue(guildId, out var voiceStream)) return;

        if (_state.SpeakCts.TryRemove(guildId, out var sCts)) { sCts.Cancel(); sCts.Dispose(); }
        var audioLock = _state.AudioPlaybackLocks.GetOrAdd(guildId, _ => new SemaphoreSlim(1, 1));
        await audioLock.WaitAsync();

        if (_state.MusicCts.TryRemove(guildId, out var oldCts)) { oldCts.Cancel(); oldCts.Dispose(); }
        var cts = new CancellationTokenSource();
        _state.MusicCts[guildId] = cts;

        Process? ffmpegProc = null;
        try
        {
            var volume = await _db.GetVolumeAsync(guildId);
            await statusMsg.ModifyAsync(m => m.Content = $"🔊 **Играю:** {track.Title}\n👤 Запросил: {track.RequestedBy}\n🔈 Громкость: {volume * 100:F0}%");

            var safeUrl = track.Url.Replace("\"", "");
            var ffmpegPsi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-hide_banner -loglevel error -reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 -i \"{safeUrl}\" -af \"volume={volume}\" -f s16le -ar 48000 -ac 2 pipe:1",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            ffmpegProc = Process.Start(ffmpegPsi)!;

            using var opusStream = new OpusEncodeStream(new NonClosingStreamWrapper(voiceStream), PcmFormat.Short, VoiceChannels.Stereo, OpusApplication.Audio);

            var playTask = Task.Run(async () =>
            {
                var buf = new byte[8192]; int n;
                while ((n = await ffmpegProc.StandardOutput.BaseStream.ReadAsync(buf, cts.Token)) > 0)
                    await opusStream.WriteAsync(buf.AsMemory(0, n), cts.Token);
                await opusStream.FlushAsync(cts.Token);
            }, cts.Token);

            await playTask;
            await ffmpegProc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Трек был пропущен или остановлен
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка воспроизведения: {Track}", track.Title);
        }
        finally
        {
            try { ffmpegProc?.Kill(entireProcessTree: true); ffmpegProc?.Dispose(); } catch { }
            audioLock.Release();
        }
    }

    private List<ToolCall> ParseRawToolCalls(string? content)
    {
        var calls = new List<ToolCall>();
        if (string.IsNullOrWhiteSpace(content)) return calls;
        var json = content.Trim();
        if (json.StartsWith("```json")) json = json[7..];
        if (json.EndsWith("```")) json = json[..^3];
        json = json.Trim();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                string? name = null;
                if (doc.RootElement.TryGetProperty("tool", out var toolProp)) name = toolProp.GetString();
                else if (doc.RootElement.TryGetProperty("tool_name", out var toolNameProp)) name = toolNameProp.GetString();
                if (string.IsNullOrEmpty(name)) return calls;

                var argsDict = new Dictionary<string, object>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name is "tool" or "tool_name") continue;
                    if (prop.Value.ValueKind == JsonValueKind.String) argsDict[prop.Name] = prop.Value.GetString()!;
                    else if (prop.Value.ValueKind == JsonValueKind.Number) argsDict[prop.Name] = prop.Value.GetInt64();
                    else if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) argsDict[prop.Name] = prop.Value.GetBoolean();
                }
                calls.Add(new ToolCall(Guid.NewGuid().ToString("N"), new FunctionCall(name, JsonSerializer.Serialize(argsDict))));
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Не удалось распарсить tool call из текста"); }
        return calls;
    }
}

// ═══════════════════════════════════════════════════════════════
//  СЛЭШ-КОМАНДЫ
// ═══════════════════════════════════════════════════════════════

public class PingModule : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("ping", "Пинг")]
    public string Ping() => $"Pong! {Context.Client.Latency.TotalMilliseconds:F0} ms";
}

public class AngerModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly BotState _state;
    public AngerModule(BotState state) => _state = state;

    [SlashCommand("anger", "Уровень злости")]
    public string GetAnger()
    {
        if (Context.Guild == null) return "Только на сервере.";
        var a = _state.Anger.GetOrAdd(Context.Guild.Id, _ => new AngerState());
        return $"Уровень злости: {a.Level}/100";
    }
}

public class StopModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly BotState _state;
    public StopModule(BotState state) => _state = state;

    [SlashCommand("stop", "Остановить всё и выйти из войса")]
    public async Task<string> Stop()
    {
        if (Context.Guild == null) return "Только на сервере.";
        var guildId = Context.Guild.Id;
        var guild = Context.Client.Cache.Guilds.GetValueOrDefault(guildId);
        if (guild == null || !guild.VoiceStates.TryGetValue(Context.User.Id, out var myVoice) || !myVoice.ChannelId.HasValue)
            return "Сначала зайди в голосовой канал.";
        if (_state.VoiceClients.TryGetValue(guildId, out var vcCheck) && vcCheck.ChannelId != myVoice.ChannelId.Value)
            return "Ты не в том голосовом канале.";

        if (_state.SpeakCts.TryRemove(guildId, out var cts)) { cts.Cancel(); cts.Dispose(); }
        if (_state.MusicCts.TryRemove(guildId, out var mCts)) { mCts.Cancel(); mCts.Dispose(); }
        if (_state.MusicQueues.TryGetValue(guildId, out var q)) q.Stop();
        if (_state.VoiceStreams.TryRemove(guildId, out var vs)) { try { await vs.DisposeAsync(); } catch { } }
        if (_state.VoiceClients.TryRemove(guildId, out var vc)) { await vc.CloseAsync(); return "Остановил всё и вышел из войса."; }
        return "Бот не в войсе.";
    }
}

public class ResetModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly BotState _state;
    public ResetModule(BotState state) => _state = state;

    [SlashCommand("reset", "Сбросить контекст и злость")]
    public string Reset()
    {
        if (Context.Guild == null) return "Только на сервере.";
        _state.History.TryRemove(Context.Guild.Id, out _);
        _state.Anger.TryRemove(Context.Guild.Id, out _);
        return "История и злость сброшены.";
    }
}

// ─── Команда установки канала логов ───
public class LogChannelModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly DatabaseService _db;
    public LogChannelModule(DatabaseService db) => _db = db;

    [SlashCommand("setlog", "Установить канал для логов бота")]
    public async Task<string> SetLogChannel(
        [SlashCommandParameter("channel", "Канал для логов")] ulong channelId)
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (Context.Guild.OwnerId != Context.User.Id)
        {
            var hasManage = Context.Guild.EveryoneRole.Permissions.HasFlag(Permissions.Administrator);
            if (!hasManage) return "Только владелец или админ.";
        }
        await _db.SetLogChannelAsync(Context.Guild.Id, channelId);
        return $"✅ Канал логов установлен: <#{channelId}>";
    }
}

// ─── Управление очередью ───
public class QueueModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly BotState _state;
    public QueueModule(BotState state) => _state = state;

    [SlashCommand("queue", "Показать очередь музыки")]
    public string ShowQueue()
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (!_state.MusicQueues.TryGetValue(Context.Guild.Id, out var queue))
            return "Очередь пуста.";

        var sb = new StringBuilder();
        if (queue.CurrentTrack != null)
            sb.AppendLine($"🔊 **Сейчас играет:** {queue.CurrentTrack.Title} ({queue.CurrentTrack.RequestedBy})");

        var upcoming = queue.Peek(10);
        if (upcoming.Count > 0)
        {
            sb.AppendLine("\n📋 **Очередь:**");
            for (int i = 0; i < upcoming.Count; i++)
                sb.AppendLine($"{i + 1}. {upcoming[i].Title} ({upcoming[i].RequestedBy})");
        }
        else if (queue.CurrentTrack == null)
            sb.AppendLine("Очередь пуста.");

        return sb.ToString();
    }

    [SlashCommand("skip", "Пропустить текущий трек")]
    public string Skip()
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (_state.MusicQueues.TryGetValue(Context.Guild.Id, out var queue))
        {
            queue.Skip();
            if (_state.MusicCts.TryRemove(Context.Guild.Id, out var cts)) { cts.Cancel(); cts.Dispose(); }
            return "⏭️ Трек пропущен.";
        }
        return "Музыка не играет.";
    }

    [SlashCommand("shuffle", "Перемешать очередь")]
    public string Shuffle()
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (_state.MusicQueues.TryGetValue(Context.Guild.Id, out var queue))
        {
            queue.Shuffle = !queue.Shuffle;
            return queue.Shuffle ? "🔀 Перемешивание включено." : "🔀 Перемешивание выключено.";
        }
        return "Очередь не найдена.";
    }

    [SlashCommand("loop", "Зациклить текущий трек")]
    public string Loop()
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (_state.MusicQueues.TryGetValue(Context.Guild.Id, out var queue))
        {
            queue.Loop = !queue.Loop;
            return queue.Loop ? "🔁 Повтор включён." : "🔁 Повтор выключен.";
        }
        return "Очередь не найдена.";
    }
}

// ─── Громкость ───
public class VolumeModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly DatabaseService _db;
    private readonly BotState _state;
    public VolumeModule(DatabaseService db, BotState state) { _db = db; _state = state; }

    [SlashCommand("volume", "Установить громкость (0-200)")]
    public async Task<string> SetVolume(
        [SlashCommandParameter("level", "Громкость в процентах (0-200)")] int level)
    {
        if (Context.Guild == null) return "Только на сервере.";
        var vol = Math.Clamp(level / 100.0, 0.0, 2.0);
        await _db.SetVolumeAsync(Context.Guild.Id, vol);
        return $"🔊 Громкость установлена на {level}%.";
    }
}

// ─── Чёрный список ───
public class BlacklistModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly DatabaseService _db;
    public BlacklistModule(DatabaseService db) => _db = db;

    [SlashCommand("blacklist", "Добавить пользователя в чёрный список")]
    public async Task<string> Add(
        [SlashCommandParameter("user", "Пользователь")] ulong userId,
        [SlashCommandParameter("reason", "Причина")] string reason = "")
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (Context.Guild.OwnerId != Context.User.Id &&
            !Context.Guild.EveryoneRole.Permissions.HasFlag(Permissions.Administrator))
            return "Нет прав.";

        await _db.AddToBlacklistAsync(Context.Guild.Id, userId, reason);
        return $"⛔ Пользователь <@{userId}> добавлен в чёрный список.";
    }

    [SlashCommand("unblacklist", "Убрать пользователя из чёрного списка")]
    public async Task<string> Remove(
        [SlashCommandParameter("user", "Пользователь")] ulong userId)
    {
        if (Context.Guild == null) return "Только на сервере.";
        await _db.RemoveFromBlacklistAsync(Context.Guild.Id, userId);
        return $"✅ Пользователь <@{userId}> убран из чёрного списка.";
    }
}

// ─── Антиспам: настройки ───
public class AntiSpamModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly DatabaseService _db;
    public AntiSpamModule(DatabaseService db) => _db = db;

    [SlashCommand("antispam", "Настроить антиспам")]
    public async Task<string> Configure(
        [SlashCommandParameter("enabled", "Включить или выключить")] bool enabled,
        [SlashCommandParameter("limit", "Максимум сообщений за окно")] int limit = 5,
        [SlashCommandParameter("window", "Размер окна в секундах")] int window = 10)
    {
        if (Context.Guild == null) return "Только на сервере.";
        if (Context.Guild.OwnerId != Context.User.Id)
            return "Настройки антиспама меняет только владелец сервера.";
        limit = Math.Clamp(limit, 2, 50);
        window = Math.Clamp(window, 3, 60);
        await _db.SetAntiSpamAsync(Context.Guild.Id, enabled, limit, window);
        return enabled ? $"🛡️ Антиспам: {limit} сообщ. за {window} сек." : "🛡️ Антиспам выключен.";
    }
}

// ─── Язык ответов ───
public class LanguageModule : ApplicationCommandModule<ApplicationCommandContext>
{
    private readonly DatabaseService _db;
    public LanguageModule(DatabaseService db) => _db = db;

    [SlashCommand("language", "Язык ответов: ru, en или auto")]
    public async Task<string> SetLanguage([SlashCommandParameter("lang", "ru / en / auto")] string lang)
    {
        if (Context.Guild == null) return "Только на сервере.";
        lang = lang.Trim().ToLowerInvariant();
        if (lang is not ("ru" or "en" or "auto")) return "Допустимо: `ru`, `en`, `auto`.";
        await _db.SetLanguageAsync(Context.Guild.Id, lang);
        return $"🌐 Язык ответов: **{lang}**.";
    }
}

// ─── Очистка состояния при уходе бота с сервера ───
public class GuildLeaveHandler : IGuildDeleteGatewayHandler
{
    private readonly BotState _state;
    public GuildLeaveHandler(BotState state) => _state = state;

    public ValueTask HandleAsync(GuildDelete guildDelete)
    {
        // Если сервер просто временно недоступен — не чистим
        if (guildDelete.Unavailable) return ValueTask.CompletedTask; // нет свойства в твоей версии NetCord — удали строку
        var id = guildDelete.Id;
        _state.History.TryRemove(id, out _);
        _state.Anger.TryRemove(id, out _);
        _state.MessageTimestamps.TryRemove(id, out _);
        _state.MusicQueues.TryRemove(id, out _);
        if (_state.SpeakCts.TryRemove(id, out var sCts)) { sCts.Cancel(); sCts.Dispose(); }
        if (_state.MusicCts.TryRemove(id, out var mCts)) { mCts.Cancel(); mCts.Dispose(); }
        if (_state.VoiceStreams.TryRemove(id, out var vs)) { try { vs.Dispose(); } catch { } }
        if (_state.VoiceClients.TryRemove(id, out var vc)) { try { _ = vc.CloseAsync(); } catch { } }
        if (_state.AudioPlaybackLocks.TryRemove(id, out var sem)) sem.Dispose();
        return ValueTask.CompletedTask;
    }
}

// ─── DTO для JSON (без лишних пробелов в именах!) ───
public record ChatMessage
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("content")] public JsonElement? Content { get; init; }
    [JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolCall>? ToolCalls { get; init; }
    [JsonPropertyName("tool_call_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; init; }
}

public record ToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("function")] FunctionCall Function);

public record FunctionCall(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

public record LlmResponse(
    [property: JsonPropertyName("choices")] List<Choice>? Choices);

public record Choice(
    [property: JsonPropertyName("message")] ChatMessage Message,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);