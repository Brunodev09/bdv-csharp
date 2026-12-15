namespace BdvEngine.Dom.Css;

/// <summary>The user-agent stylesheet: Chrome's html.css defaults (macOS) for the elements game UIs use.</summary>
internal static class UserAgent
{
    public const string Css = """
html, address, blockquote, body, center, dialog, div, figure, figcaption, footer, form, header, hr, legend, listing, main, p,
plaintext, pre, search, xmp, article, aside, h1, h2, h3, h4, h5, h6, hgroup, nav, section, details, summary, fieldset, optgroup { display: block }
head, link, meta, script, style, title, template, area, base, basefont, datalist, noscript, param, rp { display: none }
[hidden] { display: none }
html { color: canvastext; font-family: Times; font-size: 16px }
body { margin: 8px }
p { margin-top: 1em; margin-bottom: 1em }
blockquote { margin: 1em 40px }
h1 { font-size: 2em; margin-top: 0.67em; margin-bottom: 0.67em; font-weight: bold }
h2 { font-size: 1.5em; margin-top: 0.83em; margin-bottom: 0.83em; font-weight: bold }
h3 { font-size: 1.17em; margin-top: 1em; margin-bottom: 1em; font-weight: bold }
h4 { margin-top: 1.33em; margin-bottom: 1.33em; font-weight: bold }
h5 { font-size: 0.83em; margin-top: 1.67em; margin-bottom: 1.67em; font-weight: bold }
h6 { font-size: 0.67em; margin-top: 2.33em; margin-bottom: 2.33em; font-weight: bold }
ul, menu, dir { display: block; list-style-type: disc; margin-top: 1em; margin-bottom: 1em; padding-left: 40px }
ol { display: block; list-style-type: decimal; margin-top: 1em; margin-bottom: 1em; padding-left: 40px }
li { display: list-item }
:is(dir, dl, menu, ol, ul) :is(dir, dl, menu, ol, ul) { margin-top: 0; margin-bottom: 0 }
:is(dir, menu, ol, ul) :is(dir, menu, ul) { list-style-type: circle }
:is(dir, menu, ol, ul) :is(dir, menu, ol, ul) :is(dir, menu, ul) { list-style-type: square }
dl { display: block; margin-top: 1em; margin-bottom: 1em }
dt { display: block }
dd { display: block; margin-left: 40px }
pre, xmp, plaintext, listing { font-family: monospace; white-space: pre; margin-top: 1em; margin-bottom: 1em }
code, kbd, samp, tt { font-family: monospace }
b, strong { font-weight: bolder }
i, cite, em, var, dfn, address { font-style: italic }
u, ins { text-decoration: underline }
s, strike, del { text-decoration: line-through }
small { font-size: smaller }
big { font-size: larger }
sub { vertical-align: sub; font-size: smaller }
sup { vertical-align: super; font-size: smaller }
center { text-align: center }
nobr { white-space: nowrap }
hr { color: gray; border-style: inset; border-width: 1px; margin: 0.5em auto; overflow: hidden }
a:-webkit-any-link, a[href] { color: #0000ee; text-decoration: underline; cursor: pointer }
img { overflow: clip }
svg:not(:root) { overflow: hidden }
table { display: table; border-collapse: separate; border-spacing: 2px; border-color: gray; box-sizing: border-box; text-indent: 0 }
thead { display: table-header-group; vertical-align: middle; border-color: inherit }
tbody { display: table-row-group; vertical-align: middle; border-color: inherit }
tfoot { display: table-footer-group; vertical-align: middle; border-color: inherit }
table > tr { vertical-align: middle }
col { display: table-column }
colgroup { display: table-column-group }
tr { display: table-row; vertical-align: inherit; border-color: inherit }
td, th { display: table-cell; vertical-align: inherit; padding: 1px }
th { font-weight: bold; text-align: center }
caption { display: table-caption; text-align: center }
fieldset { margin-left: 2px; margin-right: 2px; border: 2px groove #c0c0c0; padding: 0.35em 0.75em 0.625em }
legend { padding-left: 2px; padding-right: 2px }
dialog:not([open]) { display: none }
dialog { position: absolute; left: 0; right: 0; width: fit-content; height: fit-content; margin: auto; border: solid; padding: 1em; background-color: canvas; color: canvastext }
details > summary:first-of-type { display: list-item; counter-increment: list-item 0; list-style: disclosure-closed inside }
details:not([open]) > :not(summary:first-of-type) { display: none !important }
details[open] > summary:first-of-type { list-style-type: disclosure-open }
label { cursor: default }

input, textarea, select, button { margin: 0; font: 13.333333px Arial; color: fieldtext; letter-spacing: normal; word-spacing: normal;
  line-height: normal; text-transform: none; text-indent: 0; text-shadow: none; display: inline-block; text-align: start }
input { appearance: auto; cursor: text; background-color: field; padding: 1px 2px; border: 2px inset #767676 }
input[type="hidden"] { display: none }
input[type="range"] { appearance: auto; padding: 0; border: 0; margin: 2px; color: #101010; cursor: default; background-color: transparent }
input[type="checkbox"] { appearance: auto; box-sizing: border-box; margin: 3px 3px 3px 4px; padding: 0; border: 0; cursor: default; background-color: transparent }
input[type="radio"] { appearance: auto; box-sizing: border-box; margin: 3px 3px 0 5px; padding: 0; border: 0; cursor: default; background-color: transparent }
input[type="button"], input[type="submit"], input[type="reset"] { appearance: auto; padding: 1px 6px; border: 2px outset buttonborder;
  background-color: buttonface; color: buttontext; text-align: center; cursor: default; box-sizing: border-box }
button { appearance: auto; padding: 1px 6px; border: 2px outset buttonborder; background-color: buttonface; color: buttontext;
  text-align: center; cursor: default; box-sizing: border-box; align-items: flex-start }
select { appearance: auto; box-sizing: border-box; border: 1px solid #767676; border-radius: 0; background-color: field; color: fieldtext;
  cursor: default; white-space: pre }
textarea { appearance: auto; background-color: field; border: 1px solid #767676; padding: 2px; cursor: text; white-space: pre-wrap;
  overflow-wrap: break-word; font-family: monospace; overflow: auto }
option { display: block; padding: 0 2px 1px; white-space: nowrap; min-height: 1.2em; font-weight: normal }
optgroup { font-weight: bolder }
textarea[wrap="off"] { white-space: pre; overflow-wrap: normal }
input::placeholder, textarea::placeholder { color: #757575 }
input:disabled, textarea:disabled { color: rgb(84, 84, 84); background-color: rgba(239, 239, 239, 0.3); border-color: rgba(118, 118, 118, 0.3) }
button:disabled, input[type="button"]:disabled, input[type="submit"]:disabled, input[type="reset"]:disabled, input[type="color"]:disabled {
  color: rgba(16, 16, 16, 0.3); background-color: rgba(239, 239, 239, 0.3); border-color: rgba(118, 118, 118, 0.3) }
input[type="range"]:disabled { color: rgb(197, 197, 197); background-color: transparent }
input[type="checkbox"]:disabled, input[type="radio"]:disabled { background-color: transparent; border-color: currentcolor }
select:disabled { color: rgb(128, 128, 128); opacity: 0.7; border-color: rgba(118, 118, 118, 0.3) }
:focus-visible { outline: auto 1px #101010 }
input:focus-visible, textarea:focus-visible, select:focus-visible { outline-offset: 0 }
""";
}
