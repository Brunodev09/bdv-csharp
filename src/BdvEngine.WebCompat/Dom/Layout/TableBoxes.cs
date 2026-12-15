using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>[dom-layout] The table-internal role of a box.</summary>
internal enum TableRole : byte
{
    None, Table, Caption, ColumnGroup, Column, HeaderGroup, RowGroup, FooterGroup, Row, Cell
}

internal static partial class LayoutEngine
{
    internal static TableRole RoleOf(Display d) => d switch
    {
        Display.Table or Display.InlineTable => TableRole.Table,
        Display.TableCaption => TableRole.Caption,
        Display.TableColumnGroup => TableRole.ColumnGroup,
        Display.TableColumn => TableRole.Column,
        Display.TableHeaderGroup => TableRole.HeaderGroup,
        Display.TableRowGroup => TableRole.RowGroup,
        Display.TableFooterGroup => TableRole.FooterGroup,
        Display.TableRow => TableRole.Row,
        Display.TableCell => TableRole.Cell,
        _ => TableRole.None,
    };

    /// <summary>colspan / rowspan / span changed: the table relays out its grid.</summary>
    internal static void TableStructureChanged(Element e)
    {
        for (var p = e._box; p != null; p = p.Parent)
            if (p.Kind == BoxKind.Table)
            {
                p.NeedsLayout = true;
                p.IntrinsicDirty = true;
                p.HasMeasure = false;
                MarkUp(p, true);
                return;
            }
    }

    private static bool IsSection(TableRole r) => r is TableRole.HeaderGroup or TableRole.RowGroup or TableRole.FooterGroup;

    /// <summary>A "proper table child" or another internal table box (anything but the table itself).</summary>
    private static bool IsTableInternal(LayoutBox c) => c.Role is not (TableRole.None or TableRole.Table) && !c.OutOfFlow;

    /// <summary>An anonymous table-internal box (style inherited from <paramref name="parent"/>).</summary>
    private static LayoutBox AnonTablePart(LayoutBox parent, Display d)
    {
        var cs = AnonStyle(parent.Style);
        cs.Display = d;
        cs.OriginalDisplay = d;
        var a = new LayoutBox { Anonymous = true, Style = cs, Kind = KindOfDisplay(d), Role = RoleOf(d), Parent = parent, InlineLevel = d == Display.InlineTable };
        a.TreeDirty = false;
        return a;
    }

    private static void Adopt(LayoutBox parent, LayoutBox child)
    {
        child.Parent = parent;
        parent.Children.Add(child);
    }

    /// <summary>The children of a table / row group / row / column (group): CSS 2.2 §17.2.1 as Blink's LayoutTable /
    /// LayoutTableSection / LayoutTableRow AddChild build them — white space between internal boxes goes, a run of
    /// non-section children of a table share one anonymous row group, non-row children of a row group one anonymous row,
    /// non-cell children of a row one anonymous cell; a column group keeps only its columns, a column nothing.</summary>
    private static void ArrangeTablePart(LayoutBox b, List<LayoutBox> raw)
    {
        switch (b.Kind)
        {
            case BoxKind.TableColumn:
                if (b.Role == TableRole.ColumnGroup)
                foreach (var c in raw)
                if (c.Role == TableRole.Column)
                    Adopt(b, c);
                return;
            case BoxKind.Table:
                {
                    LayoutBox? anonSection = null;
                    foreach (var c in raw)
                    {
                        if (IsCollapsibleWhitespace(c))
                            continue;
                        if (c.Role is TableRole.Caption or TableRole.ColumnGroup or TableRole.Column || IsSection(c.Role) && !c.OutOfFlow)
                        {
                            anonSection = null;
                            Adopt(b, c);
                            continue;
                        }
                        if (anonSection == null)
                        {
                            anonSection = AnonTablePart(b, Display.TableRowGroup);
                            Adopt(b, anonSection);
                        }
                        AddToSection(anonSection, c);
                    }
                    return;
                }
            case BoxKind.TableSection:
                {
                    foreach (var c in raw)
                    {
                        if (IsCollapsibleWhitespace(c))
                            continue;
                        AddToSection(b, c);
                    }
                    return;
                }
            case BoxKind.TableRow:
                {
                    foreach (var c in raw)
                    {
                        if (IsCollapsibleWhitespace(c))
                            continue;
                        AddToRow(b, c);
                    }
                    return;
                }
        }
    }

    private static void AddToSection(LayoutBox section, LayoutBox c)
    {
        if (c.Role == TableRole.Row && !c.OutOfFlow)
        {
            Adopt(section, c);
            return;
        }
        var last = section.Children.Count > 0 ? section.Children[^1] : null;
        if (last == null || !last.Anonymous || last.Role != TableRole.Row)
        {
            last = AnonTablePart(section, Display.TableRow);
            Adopt(section, last);
        }
        AddToRow(last, c);
    }

    private static void AddToRow(LayoutBox row, LayoutBox c)
    {
        if (c.Role == TableRole.Cell && !c.OutOfFlow)
        {
            Adopt(row, c);
            return;
        }
        var last = row.Children.Count > 0 ? row.Children[^1] : null;
        if (last == null || !last.Anonymous || last.Role != TableRole.Cell)
        {
            last = AnonTablePart(row, Display.TableCell);
            Adopt(row, last);
        }
        Adopt(last, c);
        // the anonymous cell's own children follow the block container rules (anonymous blocks around inline runs)
        if (last.Children.Count > 1)
            RearrangeAnonCell(last);
    }

    private static void RearrangeAnonCell(LayoutBox cell)
    {
        var kids = new List<LayoutBox>(cell.Children);
        bool anyBlock = kids.Any(k => !k.OutOfFlow && !k.InlineLevel && !(k.Anonymous && k.Kind == BoxKind.Block && k.Children.All(x => x.InlineLevel || x.OutOfFlow)));
        if (!anyBlock)
            return;
        // flatten earlier anonymous inline wrappers, then wrap inline runs again
        var flat = new List<LayoutBox>();
        foreach (var k in kids)
            if (k.Anonymous && k.Kind == BoxKind.Block && k.Role == TableRole.None && k.Element == null && k.Pseudo == null)
                flat.AddRange(k.Children);
            else
                flat.Add(k);
        cell.Children.Clear();
        var inl = new List<LayoutBox>();
        void Flush()
        {
            if (inl.Count == 0)
                return;
            if (inl.All(x => x.OutOfFlow || IsCollapsibleWhitespace(x)))
            {
                foreach (var x in inl)
                if (x.OutOfFlow)
                    Adopt(cell, x);
            }
            else
                cell.Children.Add(Anon(cell, new List<LayoutBox>(inl)));
            inl.Clear();
        }
        foreach (var k in flat)
        {
            if (k.InlineLevel || (k.OutOfFlow && inl.Count > 0))
            {
                inl.Add(k);
                continue;
            }
            Flush();
            Adopt(cell, k);
        }
        Flush();
    }

    /// <summary>Internal table boxes outside a table (a <c>display: table-cell</c> div in a block, rows in a flex item's
    /// content…): each run of them (with the white space between them) gets an anonymous table — an inline table inside an
    /// inline box — whose own children are arranged like a table's.</summary>
    private static void WrapMisparentedTableParts(LayoutBox b, List<LayoutBox> raw)
    {
        bool any = false;
        foreach (var c in raw)
        if (IsTableInternal(c))
        {
            any = true;
            break;
        }
        if (!any)
            return;
        var result = new List<LayoutBox>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var c = raw[i];
            if (!IsTableInternal(c))
            {
                result.Add(c);
                continue;
            }
            int j = i;
            var run = new List<LayoutBox>();
            while (j < raw.Count && (IsTableInternal(raw[j]) || IsCollapsibleWhitespace(raw[j]) && j + 1 < raw.Count && NextInternal(raw, j)))
            {
                if (IsTableInternal(raw[j]))
                    run.Add(raw[j]);
                j++;
            }
            var t = AnonTablePart(b, b.Kind == BoxKind.Inline ? Display.InlineTable : Display.Table);
            ArrangeTablePart(t, run);
            result.Add(t);
            i = j - 1;
        }
        raw.Clear();
        raw.AddRange(result);
    }

    private static bool NextInternal(List<LayoutBox> raw, int j)
    {
        for (int k = j + 1; k < raw.Count; k++)
        {
            if (IsTableInternal(raw[k]))
                return true;
            if (!IsCollapsibleWhitespace(raw[k]))
                return false;
        }
        return false;
    }
}
