using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using AVAFHIRExplorer.Core.Definitions;

namespace AVAFHIRExplorer.Core.Fhir;

/// <summary>
/// FHIR's XML form, both ways, guided by the R4 definitions so the two match the specification's rules: elements that
/// may repeat are arrays in JSON even with one item; booleans and numbers are JSON values, not text; a primitive's id
/// and extensions go in "_name"; element ids and an extension's url are XML attributes; the narrative's XHTML stays
/// XHTML; and XML elements are written in the order the definitions give.
/// </summary>
public static class FhirXml
{
    public const string Namespace = "http://hl7.org/fhir";
    public const string Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace Fhir = Namespace;

    // ───────────────────────────── XML to JSON ─────────────────────────────

    public static JsonObject ToJson(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException e)
        {
            throw new FormatException($"This isn't valid XML: {e.Message}", e);
        }
        var root = doc.Root ?? throw new FormatException("The XML has no root element.");
        if (root.Name.NamespaceName != Namespace) throw new FormatException($"The root element isn't in the FHIR namespace ({Namespace}).");
        return Resource(root);
    }

    private static JsonObject Resource(XElement e)
    {
        var type = e.Name.LocalName;
        var o = new JsonObject { ["resourceType"] = type };
        Fill(o, e, R4.Root(type), isResource: true);
        return o;
    }

    private static void Fill(JsonObject o, XElement e, Position? at, bool isResource)
    {
        if (!isResource && e.Attribute("id") is { } id) o["id"] = id.Value;
        if (e.Attribute("url") is { } url) o["url"] = url.Value;
        foreach (var group in e.Elements().GroupBy(c => c.Name.LocalName))
        {
            var name = group.Key;
            var items = group.ToList();
            var found = at is { } a ? R4.Child(a, name) : null;
            var type = found?.Type ?? "";
            var array = found?.Element.IsArray ?? items.Count > 1;
            if (found is { } f0 && R4.IsPrimitive(f0.Type) && !(name == "div" && items[0].Name.Namespace == Xhtml))
            {
                var values = items.Select(i => i.Attribute("value") is { } v ? Primitive(v.Value, type) : null).ToList();
                var extras = items.Select(Extras).ToList();
                if (values.Any(v => v != null)) o[name] = array ? new JsonArray(values.ToArray()) : values[0];
                if (extras.Any(x => x != null)) o["_" + name] = array ? new JsonArray(extras.ToArray()) : extras[0];
                continue;
            }
            var nodes = items.Select(i => Value(i, name, found, at)).ToList();
            o[name] = array ? new JsonArray(nodes.ToArray()) : nodes[0];
        }
    }

    private static JsonNode? Value(XElement c, string name, (ElementDef Element, string Type)? found, Position? at)
    {
        if (name == "div" && c.Name.Namespace == Xhtml) return c.ToString(SaveOptions.DisableFormatting);
        if (found?.Type is "Resource" || found is { } rf && R4.IsResource(rf.Type) || name is "resource" or "contained")
            if (c.Elements().FirstOrDefault() is { } inner) return Resource(inner);
        if (found == null && !c.HasElements) return c.Attribute("value")?.Value is { } v ? Primitive(v, "") : new JsonObject();
        var o = new JsonObject();
        Position? into = found is { } f && at is { } a ? R4.Into(a, f.Element, f.Type) : null;
        Fill(o, c, into, isResource: false);
        return o;
    }

    /// <summary>A primitive's id and extensions, as FHIR JSON puts them in "_name"; null when it has neither.</summary>
    private static JsonNode? Extras(XElement e)
    {
        var ext = e.Elements(Fhir + "extension").ToList();
        if (e.Attribute("id") == null && ext.Count == 0) return null;
        var o = new JsonObject();
        if (e.Attribute("id") is { } id) o["id"] = id.Value;
        if (ext.Count > 0)
            o["extension"] = new JsonArray(ext.Select(x => (JsonNode?)Value(x, "extension", R4.Child(new Position(R4.Type("Element")!, "Element"), "extension"), new Position(R4.Type("Element")!, "Element"))).ToArray());
        return o;
    }

    private static JsonNode Primitive(string v, string type) => type switch
    {
        "boolean" when v is "true" or "false" => JsonValue.Create(v == "true"),
        "integer" or "positiveInt" or "unsignedInt" when long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => JsonValue.Create(l),
        "decimal" when decimal.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonNode.Parse(v) ?? JsonValue.Create(d),
        "" when v is "true" or "false" => JsonValue.Create(v == "true"),
        _ => JsonValue.Create(v),
    };

    // ───────────────────────────── JSON to XML ─────────────────────────────

    /// <summary>A resource (or Bundle) written as FHIR XML.</summary>
    public static string FromJson(JsonObject resource)
    {
        var root = Element(resource);
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        var settings = new XmlWriterSettings { Indent = true, IndentChars = "  ", OmitXmlDeclaration = false, Encoding = new System.Text.UTF8Encoding(false) };
        using var stream = new MemoryStream();
        using (var w = XmlWriter.Create(stream, settings)) doc.Save(w);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static XElement Element(JsonObject resource)
    {
        var type = (string?)resource["resourceType"] ?? throw new FormatException("A resource needs a resourceType.");
        var e = new XElement(Fhir + type);
        Write(e, resource, R4.Root(type), isResource: true);
        return e;
    }

    private static void Write(XElement e, JsonObject o, Position? at, bool isResource)
    {
        var order = at is { } a ? a.Type.ChildrenOf(a.Path).Select(d => d.BaseName).ToList() : [];
        int Rank(string key)
        {
            var name = key.TrimStart('_');
            if (name == "id") return -2;
            if (name == "extension") return -1;
            var i = order.FindIndex(x => name == x || name.StartsWith(x, StringComparison.Ordinal) && name.Length > x.Length && char.IsUpper(name[x.Length]));
            return i < 0 ? int.MaxValue : i;
        }
        var keys = o.Select(p => p.Key).Where(k => k != "resourceType").Select(k => k.TrimStart('_')).Distinct().OrderBy(Rank).ToList();
        foreach (var name in keys)
        {
            var value = o[name];
            var extras = o["_" + name];
            if (!isResource && name == "id" && value is JsonValue idv) { e.SetAttributeValue("id", idv.ToString()); continue; }
            if (name == "url" && at?.Type.Name == "Extension" && value is JsonValue urlv) { e.SetAttributeValue("url", urlv.ToString()); continue; }
            var found = at is { } p ? R4.Child(p, name) : null;
            var values = value is JsonArray arr ? arr.ToList() : value != null ? [value] : [];
            var extraList = extras is JsonArray earr ? earr.ToList() : extras != null ? [extras] : [];
            var count = Math.Max(values.Count, extraList.Count);
            for (var i = 0; i < count; i++)
            {
                var v = i < values.Count ? values[i] : null;
                var x = i < extraList.Count ? extraList[i] : null;
                var child = new XElement(Fhir + name);
                if (name == "div" && v is JsonValue div)
                {
                    try
                    {
                        e.Add(XElement.Parse(div.ToString()));
                    }
                    catch (XmlException)
                    {
                        e.Add(new XElement(XName.Get("div", Xhtml), div.ToString()));
                    }
                    continue;
                }
                switch (v)
                {
                    case JsonObject inner when (string?)inner["resourceType"] is not null:
                        child.Add(Element(inner));
                        break;
                    case JsonObject inner:
                        Write(child, inner, found is { } f && at is { } a2 ? R4.Into(a2, f.Element, f.Type) : null, isResource: false);
                        break;
                    case JsonValue pv:
                        child.SetAttributeValue("value", pv.GetValueKind() switch
                        {
                            JsonValueKind.True => "true",
                            JsonValueKind.False => "false",
                            JsonValueKind.Number => pv.ToJsonString(),
                            _ => pv.ToString(),
                        });
                        break;
                }
                if (x is JsonObject xo)
                {
                    if ((string?)xo["id"] is { } xid) child.SetAttributeValue("id", xid);
                    if (xo["extension"] is JsonArray exts)
                    {
                        var elementPos = new Position(R4.Type("Element")!, "Element");
                        foreach (var ext in exts.OfType<JsonObject>())
                        {
                            var ex = new XElement(Fhir + "extension");
                            Write(ex, ext, R4.Root("Extension") is { } ep ? new Position(ep.Type, "Extension") : elementPos, isResource: false);
                            child.AddFirst(ex);
                        }
                    }
                }
                e.Add(child);
            }
        }
    }
}
