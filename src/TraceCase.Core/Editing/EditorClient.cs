using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace TraceCase.Core.Editing;

/// <summary>Finds the address of the editor page. Asked at every start, which also shows whether the editor is running.</summary>
public sealed class EditorClient(HttpClient http, IConfiguration configuration, ILogger<EditorClient> log)
{
    public bool On => configuration["Editing:Url"] is { Length: > 0 };

    /// <summary>The page people open, up to the question mark. Its host is the one we configured, whatever the editor says.</summary>
    public async Task<string> Page(string extension)
    {
        if (On)
            try
            {
                var found = XDocument.Parse(await http.GetStringAsync(configuration["Editing:Url"]!.TrimEnd('/') + "/hosting/discovery"));
                var address = found.Descendants("action").First(a => (string?)a.Attribute("ext") == extension.TrimStart('.') && (string?)a.Attribute("name") == "edit").Attribute("urlsrc")!.Value;
                return configuration["Editing:PublicUrl"]!.TrimEnd('/') + new Uri(address).AbsolutePath;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or XmlException or InvalidOperationException or UriFormatException)
            {
                log.LogWarning(e, "The online editor cannot be used");
            }
        throw new Fault("editor_down", "線上編輯暫時無法使用。已儲存的內容都還在，急著修改時可以簽出後用自己的電腦編輯。", 503);
    }
}
