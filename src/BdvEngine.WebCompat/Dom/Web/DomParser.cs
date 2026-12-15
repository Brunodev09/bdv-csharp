using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BdvEngine.Dom;

/// <summary>
/// JS <c>DOMParser</c>: <c>parseFromString(text, type)</c> → a new, detached <see cref="Document"/> (it is never rendered;
/// its scripts never run). <c>text/html</c> goes through the engine's HTML parser (the <c>&lt;head&gt;</c> /
/// <c>&lt;body&gt;</c> parts into the document's head and body, <c>&lt;title&gt;</c> → <c>document.title</c>); the XML
/// types (<c>image/svg+xml</c>, <c>application/xml</c>, <c>text/xml</c>, <c>application/xhtml+xml</c>) are parsed as XML
/// with namespaces (SVG elements are SVG elements) and the root element is placed in the body. A malformed XML string gives
/// a document holding a <c>&lt;parsererror&gt;</c> element with the error message, like the browser.
/// </summary>
public sealed class DOMParser
{
    public DOMParser()
    {
    }

    public Document parseFromString(string text, string type)
    {
        text ??= "";
        var t = (type ?? "").Trim().ToLowerInvariant();
        var doc = new Document();
        switch (t)
        {
            case "text/html":
                ParseHtml(doc, text);
                break;
            case "image/svg+xml":
            case "application/xml":
            case "text/xml":
            case "application/xhtml+xml":
                ParseXml(doc, text);
                break;
            default:
                throw new BdvEngine.Js.JsError.TypeError($"Failed to execute 'parseFromString' on 'DOMParser': The provided value '{type}' is not a valid enum value of type DOMParserSupportedType.");
        }
        return doc;
    }

    private static readonly Regex HeadRe = new(@"<head\b[^>]*>(.*?)</head\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex BodyRe = new(@"<body\b[^>]*>(.*?)(</body\s*>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex TitleRe = new(@"<title\b[^>]*>(.*?)</title\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static void ParseHtml(Document doc, string text)
    {
        var head = HeadRe.Match(text);
        var body = BodyRe.Match(text);
        string bodyHtml;
        if (body.Success)
            bodyHtml = body.Groups[1].Value;
        else
        {
            // no <body>: everything after the head (and outside <html> / <!doctype>) is body content
            bodyHtml = head.Success ? text[(head.Index + head.Length)..] : text;
            bodyHtml = Regex.Replace(bodyHtml, @"<!doctype[^>]*>|</?html\b[^>]*>", "", RegexOptions.IgnoreCase);
        }
        if (head.Success)
        {
            if (TitleRe.Match(head.Groups[1].Value) is { Success: true } title)
                doc.title = System.Net.WebUtility.HtmlDecode(title.Groups[1].Value).Trim();
            HtmlParser.ParseInto(doc.head, head.Groups[1].Value);
        }
        HtmlParser.ParseInto(doc.body, bodyHtml);
    }

    private static void ParseXml(Document doc, string text)
    {
        XDocument x;
        try
        {
            x = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException e)
        {
            var err = doc.createElementNS(Element.HTML_NS, "parsererror");
            err.textContent = "This page contains the following errors: " + e.Message;
            doc.body.appendChild(err);
            return;
        }
        if (x.Root == null)
            return;
        doc.body.appendChild(Convert(doc, x.Root));   // built detached, inserted once
    }

    private static Node Convert(Document doc, XElement e)
    {
        string ns = e.Name.NamespaceName;
        string prefix = e.GetPrefixOfNamespace(e.Name.Namespace) is { Length: > 0 } p ? p + ":" : "";
        var el = doc.createElementNS(ns.Length > 0 ? ns : null, prefix + e.Name.LocalName);
        foreach (var a in e.Attributes())
        {
            string name;
            if (a.IsNamespaceDeclaration)
                name = a.Name.Namespace == XNamespace.Xmlns ? "xmlns:" + a.Name.LocalName : "xmlns";
            else if (a.Name.Namespace == XNamespace.None)
                name = a.Name.LocalName;
            else
                name = (a.Name.Namespace == XNamespace.Xml ? "xml" : e.GetPrefixOfNamespace(a.Name.Namespace) ?? "") is { Length: > 0 } ap ? ap + ":" + a.Name.LocalName : a.Name.LocalName;
            el.setAttribute(name, a.Value);
        }
        foreach (var n in e.Nodes())
        {
            switch (n)
            {
                case XElement ce:
                    el.appendChild(Convert(doc, ce));
                    break;
                case XCData cd:
                    el.appendChild(doc.createTextNode(cd.Value));
                    break;
                case XText tx:
                    el.appendChild(doc.createTextNode(tx.Value));
                    break;
            }
        }
        return el;
    }
}
