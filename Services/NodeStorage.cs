using System.Text.Json;

namespace BlockChainP33;

public sealed class NodeStorage
{
    private readonly string _directory;
    private readonly string _statePath;

    private readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string DirectoryPath => _directory;

    public NodeStorage(int port)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        _directory = Path.Combine(
            Directory.GetCurrentDirectory(),
            "node-data",
            $"node-{port}"
        );

        _statePath = Path.Combine(_directory, "state.json");

        Directory.CreateDirectory(_directory);
    }

    public bool TryLoad(out NodeState? state, out string error)
    {
        state = null;
        error = string.Empty;

        if (!File.Exists(_statePath))
            return false;

        try
        {
            var json = File.ReadAllText(_statePath);

            var loaded = JsonSerializer.Deserialize<NodeState>(
                json,
                _options
            );

            if (loaded is null)
                throw new InvalidDataException("State file is empty.");

            if (loaded.Version != 1)
                throw new InvalidDataException("Unsupported state version.");

            if (loaded.Chain is null ||
                loaded.Mempool is null ||
                loaded.Wallets is null ||
                loaded.Peers is null)
            {
                throw new InvalidDataException("State contains missing collections.");
            }

            state = loaded;
            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;

            // Не используем повреждённый файл как рабочее состояние.
            try
            {
                var backupPath = _statePath +
                    ".corrupt-" +
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");

                File.Move(_statePath, backupPath);
            }
            catch
            {
                // Если переместить файл невозможно, оставляем его на месте.
            }

            return false;
        }
    }

    public void Save(NodeState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        Directory.CreateDirectory(_directory);

        var temporaryPath = _statePath + ".tmp";

        try
        {
            using (var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, _options);
                stream.Flush(true);
            }

            // Временный и основной файлы находятся на одном диске.
            File.Move(temporaryPath, _statePath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}