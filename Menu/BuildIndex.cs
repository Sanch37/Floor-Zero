using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

internal static partial class Presets
{
    // Do not materialize the deck or any mod-owned fields while indexing.
    // Loading a selected row still goes through Read() and normal validation.
    internal sealed record BuildRow(string FilePath, string Name, string Summary, int Picks,
        string? HeroId, string Enemy, int Level, int DeckSize)
    {
        private sealed record Header(int Version, string? Name, string? Summary, string? Enemy, string[]? Lineup,
            int DifficultyIndex, InventoryHeader? Inventory);
        private sealed record InventoryHeader([property: JsonPropertyName("character_id")] string? Hero,
            [property: JsonPropertyName("deck"), JsonConverter(typeof(DeckCountConverter))] int Count);

        private sealed class DeckCountConverter : JsonConverter<int>
        {
            public override int Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
                int count = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray) return count;
                    reader.Skip();
                    count++;
                }
                throw new JsonException();
            }

            public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
                throw new NotSupportedException();
        }

        internal static BuildRow? ReadHeader(string path, Stream stream)
        {
            var head = JsonSerializer.Deserialize<Header>(stream, Options);
            if (head is not { Version: 1, Name.Length: > 0, Enemy.Length: > 0 }) return null;
            return new(path, head.Name, head.Summary ?? "", head.Lineup?.Length ?? 1,
                head.Inventory?.Hero, head.Enemy, head.DifficultyIndex, head.Inventory?.Count ?? 0);
        }

        // Accessed only by the main-menu thread when displaying or searching
        // this row. A removed content mod leaves the original caption usable.
        private (string Language, string Text)? _caption;
        internal string LocalSummary()
        {
            string language = Lang.Code;
            if (_caption is { } cached && cached.Language == language) return cached.Text;
            string text = Summary;
            try
            {
                if (HeroId != null && ModelId.Deserialize(HeroId) is { } id &&
                    ModelDb.GetByIdOrNull<CharacterModel>(id) is { } hero && hero.Id == id &&
                    StartPreview.Lookup<MonsterModel>(Enemy) is { } enemy && enemy.Id.Entry == Enemy)
                    text = FormatSummary(hero, enemy, Picks, Level, DeckSize);
            }
            catch { /* Keep the saved caption if an ID or a mod cannot be resolved. */ }
            _caption = (language, text);
            return text;
        }

        internal Data Load() => Read(File.ReadAllText(FilePath));
    }

    internal static Task<BuildRow[]> ReadBuildIndex(CancellationToken token)
    {
        // Resolve Godot paths on the main thread. The worker only deals with
        // files and plain JSON, never with game models, UI or the game logger.
        var slots = new[] { Slot(false), Slot(true) };
        var folder = Folder;
        return Task.Run(() =>
        {
            var result = new List<BuildRow>();
            foreach (var path in slots.Concat(SavedFilesIn(folder).Select(f => f.FullName)))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(path)) continue;
                    using var stream = File.OpenRead(path);
                    if (BuildRow.ReadHeader(path, stream) is { } header) result.Add(header);
                }
                // Skip a single inaccessible or truncated preset. The training
                // preset manager keeps its own error row for that file.
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
            }
            return result.ToArray();
        }, token);
    }
}
