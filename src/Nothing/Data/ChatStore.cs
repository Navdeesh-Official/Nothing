using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Nothing;

internal sealed class ChatStore : IAsyncDisposable
{
    private sealed record PendingWrite(WorkspaceState State, ICollection<Guid> Remove);

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    private static readonly int[] FileReplaceRetryMs = new int[5] { 25, 50, 100, 200, 400 };

    private readonly Channel<PendingWrite> _writes = Channel.CreateBounded<PendingWrite>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });

    private readonly ConcurrentDictionary<Guid, byte[]> _volatilePhotos = new ConcurrentDictionary<Guid, byte[]>();

    private readonly ConcurrentDictionary<Guid, byte> _removeAfterSave = new ConcurrentDictionary<Guid, byte>();

    private readonly string _file;

    private readonly string _backupFile;

    private readonly string _photos;

    private readonly FileStream? _lock;

    private readonly Task _writer;

    private volatile bool _canWrite;

    public string? Notice { get; private set; }

    public event Action<string>? SaveFailed;

    public ChatStore(AppPaths paths)
    {
        _file = Path.Combine(paths.Data, "chats.json");
        _backupFile = _file + ".bak";
        _photos = Path.Combine(paths.Data, "images");
        try
        {
            Directory.CreateDirectory(_photos);
            _lock = new FileStream(Path.Combine(paths.Data, "nothing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            _canWrite = true;
        }
        catch (Exception error) when (IsDriveError(error))
        {
            Notice = "This folder is read-only or in use. New chats will stay in memory.";
        }
        _writer = Task.Run((Func<Task?>)WriteLoop);
    }

    public WorkspaceState Load()
    {
        if (!File.Exists(_file) && !File.Exists(_backupFile))
        {
            return WorkspaceState.Empty;
        }
        Exception? ex = null;
        if (File.Exists(_file))
        {
            try
            {
                return LoadValidatedFile(_file);
            }
            catch (Exception error) when (IsDriveError(error))
            {
                Notice = "Couldn't read chat history. This session will stay in memory.";
                _canWrite = false;
                return WorkspaceState.Empty;
            }
            catch (Exception ex2) when (((ex2 is JsonException || ex2 is InvalidDataException) ? 1 : 0) != 0)
            {
                ex = ex2;
            }
        }
        if (File.Exists(_backupFile))
        {
            try
            {
                WorkspaceState result = LoadValidatedFile(_backupFile);
                if (ex != null)
                {
                    PreserveCorruptCopy(_file);
                }
                Notice = ((ex != null) ? "Recovered chat history from backup after chats.json was damaged." : "Restored chat history from backup.");
                return result;
            }
            catch (Exception ex3) when (((ex3 is JsonException || ex3 is InvalidDataException) ? true : false) || IsDriveError(ex3))
            {
            }
        }
        if (File.Exists(_file))
        {
            WorkspaceState? workspaceState = TrySalvageChats(_file);
            PreserveCorruptCopy(_file);
            if (workspaceState != null)
            {
                int num = workspaceState.Chats.Length;
                Notice = ((num > 0) ? $"Salvaged {num} valid chat(s) from a damaged chats.json." : "chats.json was damaged and reset cleanly. Earlier copy saved beside it.");
                return workspaceState;
            }
        }
        Notice = "Couldn't read chat history. Starting fresh (damaged file preserved).";
        return WorkspaceState.Empty;
    }

    private static WorkspaceState LoadValidatedFile(string path)
    {
        using FileStream utf8Json = File.OpenRead(path);
        WorkspaceState? workspaceState = JsonSerializer.Deserialize<WorkspaceState>(utf8Json, Json);
        if (workspaceState?.Chats == null)
        {
            throw new InvalidDataException("Chat history is incomplete.");
        }
        return RepairPendingChats(workspaceState);
    }

    private static WorkspaceState RepairPendingChats(WorkspaceState state)
    {
        Chat[]? array = null;
        for (int i = 0; i < state.Chats.Length; i++)
        {
            Chat chat = state.Chats[i];
            if (chat?.Messages == null)
            {
                throw new InvalidDataException("Chat history is incomplete.");
            }
            ChatMessage[]? array2 = null;
            for (int j = 0; j < chat.Messages.Length; j++)
            {
                ChatMessage chatMessage = chat.Messages[j];
                if (chatMessage?.Photos == null || chatMessage.Text == null)
                {
                    throw new InvalidDataException("Chat history is incomplete.");
                }
                if (chatMessage.State == ReplyState.Pending)
                {
                    if (array2 == null)
                    {
                        array2 = (ChatMessage[])chat.Messages.Clone();
                    }
                    array2[j] = MarkInterrupted(chatMessage);
                }
            }
            if (array2 != null)
            {
                if (array == null)
                {
                    array = (Chat[])state.Chats.Clone();
                }
                array[i] = chat with
                {
                    Messages = array2
                };
            }
        }
        if (array != null)
        {
            return state with
            {
                Chats = array
            };
        }
        return state;
    }

    private static WorkspaceState? TrySalvageChats(string path)
    {
        try
        {
            using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (jsonDocument.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (!jsonDocument.RootElement.TryGetProperty("chats", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            List<Chat> list = new List<Chat>();
            foreach (JsonElement item in value.EnumerateArray())
            {
                try
                {
                    Chat? chat = item.Deserialize<Chat>(Json);
                    if (chat?.Messages != null)
                    {
                        ChatMessage[] messages = (from m in chat.Messages
                            where m?.Photos != null && m.Text != null
                            select (m.State != ReplyState.Pending) ? m : MarkInterrupted(m)).ToArray();
                        list.Add(chat with
                        {
                            Messages = messages
                        });
                    }
                }
                catch (JsonException)
                {
                }
            }
            Guid? activeChat = null;
            if (jsonDocument.RootElement.TryGetProperty("activeChat", out var value2) && value2.ValueKind == JsonValueKind.String && Guid.TryParse(value2.GetString(), out var parsedId) && list.Any((Chat c) => c.Id == parsedId))
            {
                activeChat = parsedId;
            }
            return WorkspaceState.Empty with
            {
                ActiveChat = activeChat,
                Chats = list.ToArray()
            };
        }
        catch (Exception ex2) when (((ex2 is JsonException || ex2 is IOException || ex2 is UnauthorizedAccessException) ? 1 : 0) != 0)
        {
            return null;
        }
    }

    private static void PreserveCorruptCopy(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string destFileName = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
                File.Copy(path, destFileName, overwrite: false);
            }
        }
        catch (Exception error) when (IsDriveError(error))
        {
        }
    }

    private static ChatMessage MarkInterrupted(ChatMessage message)
    {
        return message with
        {
            State = ReplyState.Stopped,
            Detail = "Interrupted when Nothing closed.",
            Search = message.Search is { } search ? StopSearch(search) : null,
            Searches = message.Searches?.Select(StopSearch).ToArray(),
            Activities = message.Activities?.Select(activity => !activity.Pending ? activity : activity with
            {
                Label = activity.IsOffice ? "File creation interrupted" : "PowerShell interrupted",
                Pending = false
            }).ToArray()
        };
    }

    private static SearchActivity StopSearch(SearchActivity activity)
    {
        if (activity.Phase != SearchPhase.Running)
        {
            return activity;
        }
        return activity with
        {
            Phase = SearchPhase.Canceled
        };
    }

    public void Save(WorkspaceState state, IEnumerable<Guid>? remove = null)
    {
        if (remove != null)
        {
            foreach (Guid item in remove)
            {
                if (_canWrite)
                {
                    _removeAfterSave.TryAdd(item, 0);
                }
                else
                {
                    _volatilePhotos.TryRemove(item, out _);
                }
            }
        }
        if (_canWrite)
        {
            ChannelWriter<PendingWrite> writer = _writes.Writer;
            ICollection<Guid> remove2;
            if (!_removeAfterSave.IsEmpty)
            {
                remove2 = _removeAfterSave.Keys;
            }
            else
            {
                ICollection<Guid> collection = new List<Guid>();
                remove2 = collection;
            }
            writer.TryWrite(new PendingWrite(state, remove2));
        }
    }

    public void CachePhoto(PendingPhoto image)
    {
        _volatilePhotos.TryAdd(image.Photo.Id, image.Bytes);
    }

    private async Task WritePendingPhotosAsync(WorkspaceState state)
    {
        if (_volatilePhotos.IsEmpty)
        {
            return;
        }
        foreach (Photo photo in state.StoredPhotos())
        {
            if (!_volatilePhotos.TryGetValue(photo.Id, out byte[]? value))
            {
                continue;
            }
            string target = PhotoFile(photo);
            if (!File.Exists(target))
            {
                string staged = target + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(staged, value).ConfigureAwait(continueOnCapturedContext: false);
                    await ReplaceFileAsync(staged, target).ConfigureAwait(continueOnCapturedContext: false);
                }
                finally
                {
                    TryDelete(staged);
                }
            }
            _volatilePhotos.TryRemove(photo.Id, out _);
        }
    }

    public Task<byte[]> ReadPhotoAsync(Photo photo, CancellationToken cancellation = default(CancellationToken))
    {
        if (cancellation.IsCancellationRequested)
        {
            return Task.FromCanceled<byte[]>(cancellation);
        }
        if (!_volatilePhotos.TryGetValue(photo.Id, out byte[]? value))
        {
            return File.ReadAllBytesAsync(PhotoFile(photo), cancellation);
        }
        return Task.FromResult(value);
    }

    private string PhotoFile(Photo photo)
    {
        return Path.Combine(_photos, photo.Id.ToString("N") + photo.Extension());
    }

    private async Task WriteLoop()
    {
        await foreach (PendingWrite write in _writes.Reader.ReadAllAsync().ConfigureAwait(continueOnCapturedContext: false))
        {
            if (!_canWrite)
            {
                continue;
            }
            string staged = _file + ".tmp";
            try
            {
                await WritePendingPhotosAsync(write.State).ConfigureAwait(continueOnCapturedContext: false);
                await using (FileStream output = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    await JsonSerializer.SerializeAsync((Stream)output, write.State, Json, default(CancellationToken)).ConfigureAwait(continueOnCapturedContext: false);
                    output.Flush(flushToDisk: true);
                }
                if (File.Exists(_file))
                {
                    string bakStage = _backupFile + ".tmp";
                    try
                    {
                        File.Copy(_file, bakStage, overwrite: true);
                        await ReplaceFileAsync(bakStage, _backupFile).ConfigureAwait(continueOnCapturedContext: false);
                    }
                    catch (Exception error) when (IsDriveError(error))
                    {
                    }
                    finally
                    {
                        TryDelete(bakStage);
                    }
                }
                await ReplaceFileAsync(staged, _file).ConfigureAwait(continueOnCapturedContext: false);
                PrunePhotos(write);
            }
            catch (Exception error2) when (IsDriveError(error2))
            {
                ReportSaveFailure();
            }
            finally
            {
                TryDelete(staged);
            }
        }
    }

    private void PrunePhotos(PendingWrite committed)
    {
        if (committed.Remove.Count == 0)
        {
            return;
        }
        HashSet<Guid> hashSet = (from photo in committed.State.StoredPhotos()
            select photo.Id).ToHashSet();
        foreach (Guid item in committed.Remove)
        {
            if (!hashSet.Contains(item))
            {
                _volatilePhotos.TryRemove(item, out _);
                string text = Path.Combine(_photos, item.ToString("N"));
                if (TryDelete(text + ".jpg") & TryDelete(text + ".png"))
                {
                    _removeAfterSave.TryRemove(item, out var _);
                }
            }
        }
    }

    private void ReportSaveFailure()
    {
        if (_canWrite)
        {
            _canWrite = false;
            this.SaveFailed?.Invoke("Couldn't write to the drive. New changes will stay in memory.");
        }
    }

    private static bool IsDriveError(Exception error)
    {
        if (error is IOException || error is UnauthorizedAccessException)
        {
            return true;
        }
        return false;
    }

    private static async Task ReplaceFileAsync(string staged, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(staged, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (IsDriveError(ex) && attempt < FileReplaceRetryMs.Length &&
                (ex.HResult & 0xffff) is 5 or 32 or 33)
            {
                await Task.Delay(FileReplaceRetryMs[attempt]).ConfigureAwait(false);
            }
        }
    }

    private static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception error) when (IsDriveError(error))
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        await _writer.ConfigureAwait(continueOnCapturedContext: false);
        _lock?.Dispose();
    }
}
