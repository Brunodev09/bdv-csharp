using System.Text.RegularExpressions;
using BdvEngine.Dom;

namespace BdvEngine.Web;

/// <summary>Loads <c>index.html</c> into the engine document (see <see cref="WebApp"/>): html / body attributes, the head
/// (title, styles, stylesheet links, Google Fonts), the body markup without scripts.</summary>
internal static class WebPage
{
    private const RegexOptions IS = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    public static string? TitleOf(string html)
    {
        var m = Regex.Match(html, @"<title[^>]*>(.*?)</title>", IS);
        return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    public static void Load(string html)
    {
        var doc = DOM.document;
        html = Regex.Replace(html, @"<!--.*?-->", "", RegexOptions.Singleline);
        var htmlTag = Regex.Match(html, @"<html\b([^>]*)>", RegexOptions.IgnoreCase);
        if (htmlTag.Success)
            CopyAttributes(htmlTag.Groups[1].Value, doc.documentElement);

        // ── head ──
        var headM = Regex.Match(html, @"<head\b[^>]*>(.*?)</head>", IS);
        if (headM.Success)
        {
            var tmp = doc.createElement("div");
            tmp.innerHTML = headM.Groups[1].Value;
            foreach (var el in tmp.children.ToList())
            {
                switch (el.localName)
                {
                    case "title":
                        doc.title = el.textContent?.Trim() ?? "";
                        break;
                    case "style":
                        el.textContent = ProcessCss(el.textContent ?? "", "/");
                        doc.head.appendChild(el);
                        break;
                    case "link":
                        Link(el);
                        break;
                    case "script":
                        Script(el);
                        break;
                    case "meta":
                    case "base":
                        break;
                    default:
                        doc.head.appendChild(el);
                        break;
                }
            }
        }

        // ── body ──
        var bodyM = Regex.Match(html, @"<body\b([^>]*)>(.*?)(?:</body>|$)", IS);
        string bodyHtml;
        if (bodyM.Success)
        {
            CopyAttributes(bodyM.Groups[1].Value, doc.body);
            bodyHtml = bodyM.Groups[2].Value;
        }
        else
            bodyHtml = headM.Success ? html[(headM.Index + headM.Length)..] : html;
        bodyHtml = Regex.Replace(bodyHtml, @"</?html\b[^>]*>", "", RegexOptions.IgnoreCase);
        bodyHtml = Regex.Replace(bodyHtml, @"<script\b([^>]*)>(.*?)</script\s*>", m =>
        {
            var tmp = doc.createElement("div");
            tmp.innerHTML = "<script " + m.Groups[1].Value + "></script>";
            if (tmp.firstElementChild is Element s)
            {
                if (m.Groups[2].Value.Trim().Length > 0)
                    s.textContent = m.Groups[2].Value;
                Script(s);
            }
            return "";
        }, IS);
        doc.body.innerHTML = bodyHtml;
    }

    private static void CopyAttributes(string attrs, Element target)
    {
        if (string.IsNullOrWhiteSpace(attrs))
            return;
        var tmp = DOM.document.createElement("div");
        tmp.innerHTML = "<span " + attrs + "></span>";
        if (tmp.firstElementChild is not Element src)
            return;
        foreach (var a in src.getAttributeNames())
            target.setAttribute(a, src.getAttribute(a) ?? "");
    }

    private static void Script(Element s)
    {
        var src = s.getAttribute("src");
        var type = s.getAttribute("type") ?? "";
        if (src != null && (type == "module" || WebApp.EntryScript == null))
        {
            if (WebApp.EntryScript != null && type == "module")
                Console.Error.WriteLine($"[web] second module script {src} (the program's entry implements {WebApp.EntryScript})");
            else
                WebApp.EntryScript = src;
        }
        else if (src == null && (s.textContent ?? "").Trim().Length > 0)
            Console.Error.WriteLine("[web] inline <script> ignored (only the compiled module program runs)");
    }

    private static void Link(Element l)
    {
        var rel = (l.getAttribute("rel") ?? "").ToLowerInvariant();
        var href = l.getAttribute("href") ?? "";
        if (!rel.Split(' ').Contains("stylesheet"))
            return;   // icon, preconnect, modulepreload, manifest …
        if (WebFonts.IsGoogleFontsUrl(href))
        {
            WebFonts.FromGoogleFontsUrl(href);
            return;
        }
        if (Regex.IsMatch(href, @"^[a-zA-Z][a-zA-Z0-9+.-]*://") && !href.StartsWith(WebApp.Origin))
        {
            Console.Error.WriteLine($"[web] remote stylesheet {href} skipped");
            return;
        }
        var path = WebApp.PagePath(href);
        var file = WebApp.ResolveUrl(path);
        if (!File.Exists(file))
        {
            Console.Error.WriteLine($"[web] stylesheet {href} not found ({file})");
            return;
        }
        if (l is HTMLLinkElement hl)
            hl._inlinedByHost = true;   // (the processed <style> below carries the sheet)
        DOM.document.head.appendChild(l);
        var st = DOM.document.createElement("style");
        st.setAttribute("data-href", href);
        st.textContent = ProcessCss(File.ReadAllText(file), path);
        DOM.document.head.appendChild(st);
    }

    /// <summary>A stylesheet as the page sees it: <c>@import</c>s of Google Fonts handled (fonts mapped) and of local
    /// sheets inlined; relative <c>url()</c>s rebased on the sheet's own page path (<paramref name="sheetPath"/>).</summary>
    public static string ProcessCss(string css, string sheetPath, int depth = 0)
    {
        string dir = sheetPath.EndsWith('/') ? sheetPath : sheetPath[..(sheetPath.LastIndexOf('/') + 1)];
        if (dir.Length == 0)
            dir = "/";
        css = Regex.Replace(css, @"@import\s+(?:url\(\s*)?(['""]?)([^'""\)\s;]+)\1\s*\)?\s*([^;]*);", m =>
        {
            var u = m.Groups[2].Value;
            if (WebFonts.IsGoogleFontsUrl(u))
            {
                WebFonts.FromGoogleFontsUrl(u);
                return "";
            }
            if (Regex.IsMatch(u, @"^[a-zA-Z][a-zA-Z0-9+.-]*://") && !u.StartsWith(WebApp.Origin))
            {
                Console.Error.WriteLine($"[web] remote @import {u} skipped");
                return "";
            }
            var p = WebApp.PagePath(u, dir);
            var f = WebApp.ResolveUrl(p);
            if (depth > 8 || !File.Exists(f))
            {
                Console.Error.WriteLine($"[web] @import {u} not found");
                return "";
            }
            return ProcessCss(File.ReadAllText(f), p, depth + 1);
        });
        if (dir == "/")
            return css;
        return Regex.Replace(css, @"url\(\s*(['""]?)([^'""\)]+)\1\s*\)", m =>
        {
            var u = m.Groups[2].Value.Trim();
            if (u.StartsWith('/') || u.StartsWith('#') || Regex.IsMatch(u, @"^[a-zA-Z][a-zA-Z0-9+.-]*:"))
                return m.Value;
            return "url(\"" + WebApp.PagePath(u, dir) + "\")";
        });
    }
}
