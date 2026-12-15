using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>
/// Onde o cache de respostas guarda os itens. A lógica (mesma etapa, termos, distância) fica no
/// <see cref="AssistantAnswerCache"/>; o armazenamento só guarda, lista e apaga por id.
/// Padrão: <see cref="FileAnswerCacheStore"/> (um arquivo, uma instância). Com várias réplicas: AiKit.Redis.
/// Falha do armazenamento nunca derruba o assistente: vira "não achei no cache".
/// </summary>
public interface IAnswerCacheStore
{
    /// <summary>Todos os itens guardados (cópia; pode ser lida sem trava).</summary>
    IReadOnlyCollection<KeyValuePair<string, CachedAnswer>> All();

    /// <summary>Grava ou troca o item com esse id.</summary>
    void Put(string id, CachedAnswer item);

    /// <summary>Apaga os itens com esses ids (os que não existem são ignorados).</summary>
    void Remove(IReadOnlyCollection<string> ids);

    /// <summary>Apaga tudo.</summary>
    void Clear();
}

/// <summary>Cache de respostas num arquivo JSON (AiKit:Assistant:CacheFile). Serve para uma instância só.</summary>
public sealed class FileAnswerCacheStore : IAnswerCacheStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger _log;
    private Dictionary<string, CachedAnswer>? _items;

    public FileAnswerCacheStore(IOptions<AssistantOptions> options, IHostEnvironment env, ILogger<FileAnswerCacheStore> log)
    {
        var f = options.Value.CacheFile;
        _path = Path.IsPathRooted(f) ? f : Path.Combine(env.ContentRootPath, f);
        _log = log;
    }

    public IReadOnlyCollection<KeyValuePair<string, CachedAnswer>> All()
    {
        lock (_lock) return Items().ToList();
    }

    public void Put(string id, CachedAnswer item)
    {
        lock (_lock)
        {
            Items()[id] = item;
            Save();
        }
    }

    public void Remove(IReadOnlyCollection<string> ids)
    {
        lock (_lock)
        {
            var items = Items();
            var removed = 0;
            foreach (var id in ids) if (items.Remove(id)) removed++;
            if (removed > 0) Save();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items = [];
            Save();
        }
    }

    private Dictionary<string, CachedAnswer> Items()
    {
        if (_items is not null) return _items;
        _items = [];
        try
        {
            if (File.Exists(_path))
            {
                // Formato do arquivo: lista de itens (o mesmo das versões anteriores). O id é recalculado pelo cache.
                var list = JsonSerializer.Deserialize<List<CachedAnswer>>(File.ReadAllText(_path), Json) ?? [];
                foreach (var item in list) _items[AssistantAnswerCache.IdOf(item.Question, item.Stage)] = item;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Assistente IA: cache de respostas ilegível; começando vazio.");
        }
        return _items;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items!.Values.OrderBy(i => i.Created).ToList(), Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Assistente IA: não foi possível gravar o cache de respostas.");
        }
    }
}
