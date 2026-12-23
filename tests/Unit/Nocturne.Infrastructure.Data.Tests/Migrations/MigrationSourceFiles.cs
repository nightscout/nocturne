using System.Text.RegularExpressions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Match = System.Text.RegularExpressions.Match;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Reads shipped migrations as source text. A migration's SQL is a string handed to PostgreSQL, so
/// nothing about it is reachable through the EF model or through a SQLite test database; the file
/// is the only thing a test can hold it to.
/// </summary>
internal static class MigrationSourceFiles
{
    /// <summary>
    /// Every migration source file. A migration is timestamp-prefixed, so anything else sharing
    /// the folder — the model snapshot, a shared SQL-constants helper — is not one, and is skipped
    /// rather than handed to a parser that would reject it.
    /// </summary>
    public static IReadOnlyList<string> All() =>
        Directory.GetFiles(Location(), "*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal))
            .Where(f => TimestampPrefixed.IsMatch(Path.GetFileNameWithoutExtension(f)))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Source text of the single migration whose name ends with <paramref name="name"/>, which is
    /// the part of the file name after the timestamp.
    /// </summary>
    public static string Text(string name) =>
        File.ReadAllText(All().Single(f =>
            Path.GetFileNameWithoutExtension(f).EndsWith("_" + name, StringComparison.Ordinal)));

    /// <summary>
    /// The bare table name in a captured SQL or builder reference: the leading segment, before any
    /// argument list, alias or trailing punctuation, unqualified, unquoted and lowercased.
    /// <c>tbl(col)</c>, <c>tbl)</c>, <c>public.tbl</c> and <c>"tbl"</c> all yield <c>tbl</c>. The
    /// capture is migration source, not SQL, so the whitespace ending the name may be a C# escape
    /// sequence and a quote around it is escaped as well: the escaped quote is unescaped first,
    /// then a backslash ends the name like any other delimiter. A derived table
    /// (<c>(VALUES …)</c>) yields an empty string, which matches no table.
    /// </summary>
    public static string BareTableName(string captured) =>
        Regex.Split(Unescaped(captured), @"[();,\s\\]")[0]
            .Split('.')[^1]
            .Trim('"')
            .ToLowerInvariant();

    /// <summary>
    /// A captured reference with C#-escaped quotes turned back into quotes, for anything that has
    /// to recognise the shape of a reference rather than just its leading segment.
    /// </summary>
    public static string Unescaped(string captured) =>
        captured.Replace("\\\"", "\"", StringComparison.Ordinal);

    /// <summary>
    /// What <see cref="ResolveTable"/> yields for a target that is not a plain name, which no
    /// <c>CreateTable</c> can match, so a guard reports it instead of skipping it.
    /// </summary>
    public const string UnresolvedTable = "<table not resolvable to a literal name>";

    /// <summary>
    /// The table a captured reference names, or <see cref="UnresolvedTable"/> when it is not a
    /// plain name: an interpolated <c>{table}</c> hole, or a loop variable.
    /// </summary>
    public static string ResolveTable(string captured)
    {
        var bare = BareTableName(captured);

        return PlainTableName.IsMatch(bare) ? bare : UnresolvedTable;
    }

    /// <summary>
    /// The table a builder call targets: the named <c>table:</c> argument, or for a positional
    /// call the second string literal. <c>CreateIndex</c>, <c>AddUniqueConstraint</c> and
    /// <c>AddPrimaryKey</c> all take (name, table, …).
    /// </summary>
    public static string FluentTable(string arguments) =>
        TableArgument.Match(arguments) is { Success: true } named
            ? ResolveTable(named.Groups[1].Value)
            : PositionalTableArgument.Match(arguments) is { Success: true } positional
                ? ResolveTable(positional.Groups[1].Value)
                : UnresolvedTable;

    /// <summary>
    /// The tables a migration's <c>Up</c> creates, which hold no rows yet. A table that is not a
    /// literal name is left out, so it exempts nothing.
    /// </summary>
    public static IReadOnlySet<string> TablesCreatedIn(string up) =>
        new[] { FluentCreateTable, SqlCreateTable }
            .SelectMany(r => r.Matches(up).Select(m => ResolveTable(m.Groups[1].Value)))
            .Where(t => t != UnresolvedTable)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A unique or primary key constraint added to <see cref="Table"/> at <see cref="Position"/>.
    /// <see cref="UsesExistingIndex"/> is the raw <c>USING INDEX</c> attach of an index the migration
    /// built earlier, which builds nothing; every other form builds its own index.
    /// </summary>
    public readonly record struct KeyConstraint(int Position, string Table, bool UsesExistingIndex);

    /// <summary>
    /// The fluent <c>AddUniqueConstraint</c> and <c>AddPrimaryKey</c> calls in <paramref name="up"/>, and
    /// every clause of a raw <c>ALTER TABLE</c> that adds a unique or primary key constraint:
    /// <c>ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY</c>, or a column added with either, which builds its
    /// index just the same. Each has the table it names, which is <see cref="UnresolvedTable"/> when
    /// not a literal.
    /// </summary>
    /// <remarks>
    /// Not seen: <c>ADD CONSTRAINT … EXCLUDE</c>, which builds an index and has no <c>USING INDEX</c> form;
    /// a clause after a <c>;</c> inside its statement; a key after a comma inside a literal or a quoted name
    /// (<c>DEFAULT 'a,b' UNIQUE</c>). A key word in a column default (<c>DEFAULT 'UNIQUE'</c>) reads as a key.
    /// </remarks>
    public static IEnumerable<KeyConstraint> KeyConstraintsIn(string up)
    {
        foreach (Match match in FluentKeyConstraint.Matches(up))
            yield return new(match.Index, FluentTable(match.Groups[1].Value), false);

        foreach (Match statement in AlterTable.Matches(up))
        {
            var table = ResolveTable(statement.Groups[1].Value);

            foreach (var clause in TopLevelClauses(statement.Groups[2].Value))
            {
                if (ConstraintClause.Match(clause) is { Success: true } constraint)
                    yield return new(statement.Index, table, constraint.Groups[1].Success);
                else if (ColumnClause.IsMatch(clause) && ColumnKey.IsMatch(clause))
                    yield return new(statement.Index, table, false);
            }
        }
    }

    /// <summary>
    /// <paramref name="actions"/> split at the commas outside parentheses, so a column type such as
    /// <c>numeric(10, 2)</c> stays in one clause.
    /// </summary>
    private static IEnumerable<string> TopLevelClauses(string actions)
    {
        var depth = 0;
        var start = 0;

        for (var i = 0; i < actions.Length; i++)
        {
            switch (actions[i])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth <= 0:
                    yield return actions[start..i];
                    start = i + 1;
                    break;
            }
        }

        yield return actions[start..];
    }

    /// <summary>Migration name — the file name a guard reports and an allowlist keys on.</summary>
    public static string Name(string file) => Path.GetFileNameWithoutExtension(file);

    /// <summary>
    /// Whole source text, for the questions <see cref="UpBody"/> cannot answer: a migration's
    /// table list is routinely a class-level array its <c>Up</c> only loops over.
    /// </summary>
    public static string Source(string file) => File.ReadAllText(file);

    /// <summary>
    /// Text of the migration's <c>Up</c> method. Only <c>Up</c> runs on the startup migration
    /// chain, and <c>Down</c> routinely recreates the very indexes <c>Up</c> replaced. Sliced at
    /// the <c>Down</c> signature rather than by brace matching: migration SQL lives in
    /// interpolated raw string literals whose <c>{table}</c> holes are not C# braces.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The signature was not found. Returning an empty body instead would silently clear every
    /// guard that scans it, so a shape this cannot parse has to stop the run.
    /// </exception>
    public static string UpBody(string file) => UpBodyOf(Source(file), Name(file));

    private static string UpBodyOf(string source, string name)
    {
        var start = source.IndexOf("void Up(", StringComparison.Ordinal);

        if (start < 0)
            throw new InvalidOperationException(
                $"No 'void Up(' in {name}; a guard cannot scan a method it cannot find.");

        var end = source.IndexOf("void Down(", start, StringComparison.Ordinal);

        return end < 0 ? source[start..] : source[start..end];
    }

    /// <summary>
    /// The same text with every C# and SQL comment overwritten by spaces, so a commented-out
    /// statement cannot satisfy a guard while offsets stay comparable to the original.
    /// <para>
    /// A comment marker inside a string literal is blanked too, so this withholds evidence rather
    /// than manufacturing it. That direction is only safe on a path where missing evidence means
    /// FAIL — recognising a cleanup, or recognising the new-table exemption. On a path that
    /// detects offenders, withheld evidence is a false green, so scan raw text there instead.
    /// </para>
    /// </summary>
    public static string WithCommentsBlanked(string source) => Blanked(source, Comment);

    /// <summary>
    /// <paramref name="source"/> with its C# comments, and the SQL comments inside its string literals,
    /// overwritten by spaces. Unlike <see cref="WithCommentsBlanked"/>, it reads the string literals, so
    /// a <c>//</c> inside a string (a URL) and a <c>--</c> inside a SQL literal stay text. For a guard
    /// that detects offenders, where text blanked by mistake is a false green.
    /// </summary>
    public static string WithOnlyCommentsBlanked(string source) => Scan(source).Text;

    /// <summary>
    /// <paramref name="source"/> with its comments and the content of its string literals overwritten by
    /// spaces, the quotes kept: the code alone, whose calls and semicolons are the program's.
    /// </summary>
    public static string CodeOnly(string source)
    {
        var (text, literals) = Scan(source);
        var code = text.ToCharArray();
        foreach (var literal in literals)
            for (var i = literal.Start; i < literal.End; i++)
                if (code[i] is not ('\r' or '\n'))
                    code[i] = ' ';
        return new string(code);
    }

    /// <summary>The content of a C# string literal, between its quotes.</summary>
    /// <param name="Dollars">The <c>$</c> before an interpolated literal: a hole is that many braces.</param>
    public readonly record struct StringLiteral(int Start, int End, int Dollars, bool Verbatim, bool Raw)
    {
        /// <summary>An interpolated literal, whose holes are not its text.</summary>
        public bool Interpolated => Dollars > 0;
    }

    /// <summary>
    /// The string literals of <paramref name="source"/>, and its text with C# comments and the SQL
    /// comments inside those literals blanked.
    /// </summary>
    public static (string Text, IReadOnlyList<StringLiteral> Literals) Scan(string source)
    {
        var text = source.ToCharArray();
        var literals = new List<StringLiteral>();
        var n = source.Length;
        var i = 0;

        void Blank(int from, int to)
        {
            for (var k = from; k < to && k < n; k++)
                if (text[k] is not ('\r' or '\n'))
                    text[k] = ' ';
        }

        int LineEnd(int from)
        {
            var end = source.IndexOfAny(['\r', '\n'], from);
            return end < 0 ? n : end;
        }

        while (i < n)
        {
            if (source[i] == '/' && i + 1 < n && source[i + 1] == '/')
            {
                var lineEnd = LineEnd(i);
                Blank(i, lineEnd);
                i = lineEnd;
                continue;
            }

            if (source[i] == '/' && i + 1 < n && source[i + 1] == '*')
            {
                var close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var commentEnd = close < 0 ? n : close + 2;
                Blank(i, commentEnd);
                i = commentEnd;
                continue;
            }

            if (source[i] == '\'')
            {
                i += i + 1 < n && source[i + 1] == '\\' ? 4 : 3;
                continue;
            }

            var quote = i;
            while (quote < n && source[quote] is '$' or '@')
                quote++;
            if (quote >= n || source[quote] != '"')
            {
                i = quote == i ? i + 1 : quote;
                continue;
            }

            var prefix = source[i..quote];
            var dollars = prefix.Count(c => c == '$');
            var verbatim = prefix.Contains('@');
            var quotes = 0;
            while (quote + quotes < n && source[quote + quotes] == '"')
                quotes++;

            int start, end, after;
            if (quotes >= 3)
            {
                start = quote + quotes;
                var close = source.IndexOf(new string('"', quotes), start, StringComparison.Ordinal);
                end = close < 0 ? n : close;
                after = close < 0 ? n : close + quotes;
                literals.Add(new StringLiteral(start, end, dollars, verbatim, Raw: true));
            }
            else if (quotes == 2 && !verbatim)
            {
                start = end = quote + 1;
                after = quote + 2;
                literals.Add(new StringLiteral(start, end, dollars, verbatim, Raw: false));
            }
            else
            {
                start = quote + 1;
                end = start;
                while (end < n)
                {
                    if (verbatim)
                    {
                        if (source[end] == '"' && end + 1 < n && source[end + 1] == '"')
                        {
                            end += 2;
                            continue;
                        }

                        if (source[end] == '"')
                            break;
                    }
                    else
                    {
                        if (source[end] == '\\')
                        {
                            end += 2;
                            continue;
                        }

                        if (source[end] is '"' or '\n')
                            break;
                    }

                    end++;
                }

                end = Math.Min(end, n);
                after = Math.Min(end + 1, n);
                literals.Add(new StringLiteral(start, end, dollars, verbatim, Raw: false));
            }

            BlankSqlComments(text, source, start, end);
            i = after;
        }

        return (new string(text), literals);
    }

    /// <summary>SQL with its <c>--</c> and <c>/* */</c> comments, outside its single-quoted literals, blanked.</summary>
    public static string SqlCommentsBlanked(string sql)
    {
        var text = sql.ToCharArray();
        BlankSqlComments(text, sql, 0, sql.Length);
        return new string(text);
    }

    /// <summary>The text a literal holds, its C# escapes undone.</summary>
    public static string LiteralText(string source, StringLiteral literal)
    {
        var raw = source[literal.Start..literal.End];
        return literal.Raw ? raw
            : literal.Verbatim ? raw.Replace("\"\"", "\"", StringComparison.Ordinal)
            : Regex.Unescape(raw);
    }

    /// <summary>
    /// The text of an interpolated literal whose every hole names a string constant of
    /// <paramref name="constants"/> that holds one plain literal, with each hole filled; null when a
    /// hole is anything else.
    /// </summary>
    public static string? FilledText(string source, StringLiteral literal, IReadOnlyDictionary<string, string> constants)
    {
        var text = LiteralText(source, literal);
        if (!literal.Interpolated)
            return text;

        var open = new string('{', literal.Dollars);
        var close = new string('}', literal.Dollars);
        var hole = new Regex($@"(?<!\{{){Regex.Escape(open)}(?<expression>[^{{}}]*){Regex.Escape(close)}(?!\}})");
        var unfilled = false;
        var filled = hole.Replace(text, m =>
        {
            var name = m.Groups["expression"].Value.Trim();
            if (constants.TryGetValue(name, out var declaration)
                && Scan(declaration).Literals is [{ Interpolated: false } value])
                return LiteralText(declaration, value);
            unfilled = true;
            return m.Value;
        });
        if (unfilled)
            return null;
        return literal.Raw ? filled : filled.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal);
    }

    private static void BlankSqlComments(char[] text, string source, int from, int to)
    {
        var k = from;
        while (k < to)
        {
            int end;
            if (source[k] == '\'')
            {
                var close = source.IndexOf('\'', k + 1, to - k - 1);
                k = close < 0 ? to : close + 1;
                continue;
            }

            if (source[k] == '-' && k + 1 < to && source[k + 1] == '-')
            {
                var line = source.IndexOfAny(['\r', '\n'], k, to - k);
                end = line < 0 ? to : line;
            }
            else if (source[k] == '/' && k + 1 < to && source[k + 1] == '*')
            {
                var close = source.IndexOf("*/", k + 2, to - k - 2, StringComparison.Ordinal);
                end = close < 0 ? to : close + 2;
            }
            else
            {
                k++;
                continue;
            }

            for (var b = k; b < end; b++)
                if (text[b] is not ('\r' or '\n'))
                    text[b] = ' ';
            k = end;
        }
    }

    /// <summary>
    /// A migration's source as the chain runs it: the whole class without the body of <c>Down</c>, and without
    /// the string members (<c>const</c>, <c>static readonly</c>, get-only properties) and the helper methods that only
    /// <c>Down</c> reads, to a fixpoint: a helper only a blanked helper calls goes too.
    /// What <c>Up</c> runs, then, includes the SQL a constant or a property holds and a helper method declared
    /// before or after <c>Up</c> returns. Every guard of a migration's writes or risks reads this text.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The source has no <c>Up</c>: a guard cannot scan a method it cannot find.
    /// </exception>
    public static string UpAndItsSql(string source)
    {
        UpBodyOf(source, "the source");
        var code = CodeOnly(source);
        var chars = source.ToCharArray();
        var down = code.IndexOf("void Down(", StringComparison.Ordinal);
        var downText = "";
        if (down >= 0)
        {
            var end = EndOfMember(code, down);
            downText = code[down..end];
            BlankRange(chars, down, end);
        }

        var restCode = CodeOnly(new string(chars));
        var className = Regex.Match(restCode, @"\bclass\s+(\w+)") is { Success: true } owner ? Regex.Escape(owner.Groups[1].Value) : "this";
        var blanked = true;
        while (blanked)
        {
            blanked = false;
            foreach (var (name, from, end) in DeclaredMembers(restCode))
            {
                var escaped = Regex.Escape(name);
                var word = new Regex($@"(?<![\w.]){escaped}\b");
                var reference = new Regex($@"(?:(?<![\w.])|(?<![\w.])(?:this|{className})\s*\.\s*){escaped}\b");
                var elsewhere = restCode[..from] + restCode[end..];
                if (!word.IsMatch(downText) || reference.IsMatch(elsewhere) || NamedInAHole(chars, name, from, end))
                    continue;
                downText += restCode[from..end];
                BlankRange(chars, from, end);
                restCode = CodeOnly(new string(chars));
                blanked = true;
                break;
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// Whether an interpolated literal outside <c>[from, end)</c> holds <paramref name="name"/>: <c>CodeOnly</c>
    /// blanks a hole with the rest of the literal, so a member only a hole names would look unused.
    /// </summary>
    private static bool NamedInAHole(char[] chars, string name, int from, int end)
    {
        var text = new string(chars);
        var word = new Regex($@"\b{Regex.Escape(name)}\b");
        return Scan(text).Literals.Any(l => l.Interpolated && (l.Start < from || l.Start >= end)
            && word.IsMatch(text.AsSpan(l.Start, l.End - l.Start).ToString()));
    }

    /// <summary>
    /// The string members and the methods (other than <c>Up</c>, <c>Down</c> and <c>BuildTargetModel</c>) a source
    /// declares, each with the range it spans.
    /// </summary>
    private static IEnumerable<(string Name, int From, int End)> DeclaredMembers(string code)
    {
        foreach (Match member in StringMember.Matches(code))
        {
            var end = code.IndexOf(';', member.Index + member.Length);
            yield return (member.Groups["name"].Value, member.Index, end < 0 ? code.Length : end + 1);
        }

        foreach (Match method in MethodMember.Matches(code))
        {
            var name = method.Groups["name"].Value;
            if (name is "Up" or "Down" or "BuildTargetModel")
                continue;
            yield return (name, method.Index, EndOfMember(code, method.Index + method.Length));
        }
    }

    private static readonly Regex MethodMember = new(
        @"(?<![\w.])(?:(?:public|private|internal|protected|static|async|virtual|sealed)\s+)+[\w<>\[\],.?]+(?:\s*<[^<>()]*>)?\s+(?<name>\w+)\s*(?:<[^<>()]*>)?\s*\(",
        RegexOptions.Compiled);

    private static void BlankRange(char[] text, int from, int to)
    {
        for (var i = from; i < to; i++)
            if (text[i] is not ('\r' or '\n'))
                text[i] = ' ';
    }

    private static readonly Regex StringMember = new(
        @"\b(?:const\s+|static\s+|readonly\s+|internal\s+|private\s+|public\s+)*string\s+(?<name>\w+)\s*(?:\{\s*get;\s*\}\s*=|=>|=)(?!=)",
        RegexOptions.Compiled);

    /// <summary>The end of the method whose signature starts at <paramref name="start"/>: its braces, or its <c>=&gt;</c> to a semicolon.</summary>
    private static int EndOfMember(string code, int start)
    {
        var arrow = code.IndexOf("=>", start, StringComparison.Ordinal);
        var open = code.IndexOf('{', start);
        if (open < 0 || arrow >= 0 && arrow < open)
        {
            var semicolon = code.IndexOf(';', start);
            return semicolon < 0 ? code.Length : semicolon + 1;
        }

        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '{')
                depth++;
            else if (code[i] == '}' && --depth == 0)
                return i + 1;
        }

        return code.Length;
    }

    /// <summary>
    /// The class-level <c>const string</c> and <c>static readonly string</c> declarations of a source,
    /// by name, each up to its semicolon.
    /// </summary>
    public static IReadOnlyDictionary<string, string> StringDeclarations(string source)
    {
        var code = CodeOnly(source);
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match declaration in StringDeclaration.Matches(code))
        {
            var end = code.IndexOf(';', declaration.Index + declaration.Length);
            declarations[declaration.Groups["name"].Value] =
                source[declaration.Index..(end < 0 ? source.Length : end + 1)];
        }

        return declarations;
    }

    private static readonly Regex StringDeclaration = new(
        @"\b(?:const|static\s+readonly)\s+string\s+(?<name>\w+)\s*=", RegexOptions.Compiled);

    /// <summary>
    /// <see cref="WithCommentsBlanked"/>, additionally blanking single-quoted SQL literals, for
    /// questions about SQL structure that a keyword inside a literal would answer wrongly.
    /// Comments go first, so an apostrophe in prose cannot pair with a real literal's quote.
    /// </summary>
    public static string WithCommentsAndSqlLiteralsBlanked(string source) =>
        Blanked(WithCommentsBlanked(source), SqlLiteral);

    private static string Blanked(string source, Regex region)
    {
        var blanked = source.ToCharArray();

        foreach (Match match in region.Matches(source))
            for (var i = match.Index; i < match.Index + match.Length; i++)
                if (blanked[i] is not ('\r' or '\n'))
                    blanked[i] = ' ';

        return new string(blanked);
    }

    /// <summary>
    /// <see cref="ShareRlsPolicy.TenantScopedTableNames"/> as a lowercased set, for comparison
    /// against table names lifted out of SQL by <see cref="BareTableName"/>.
    /// </summary>
    public static IReadOnlySet<string> TenantScopedTableNames() => ScopedTables.Value;

    private static readonly Lazy<IReadOnlySet<string>> ScopedTables = new(() =>
    {
        using var context = OfflineDbContext.Create();

        return ShareRlsPolicy.TenantScopedTableNames(context.Model)
            .Select(n => n.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
    });

    private static readonly Regex PlainTableName = new(@"^\w+$", RegexOptions.Compiled);

    private static readonly Regex FluentCreateTable = new(
        @"\.CreateTable\s*\(\s*name\s*:\s*""([^""]+)""", RegexOptions.Compiled);

    private static readonly Regex TableArgument = new(@"table\s*:\s*""([^""]+)""", RegexOptions.Compiled);

    private static readonly Regex PositionalTableArgument = new(
        @"^\s*""[^""]*""\s*,\s*""([^""]+)""", RegexOptions.Compiled);

    private static readonly Regex SqlCreateTable = new(
        @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(\S+)", Sql);

    private static readonly Regex FluentKeyConstraint = new(
        @"\.(?:AddUniqueConstraint|AddPrimaryKey)\s*\(([^;]*?)\)\s*;", RegexOptions.Compiled);

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled;

    /// <summary>The table and the rest of the statement, up to its semicolon.</summary>
    private static readonly Regex AlterTable = new(
        @"ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(\S+)([^;]*)", Sql);

    /// <summary>
    /// A constraint clause. <c>ADD</c> is searched for rather than anchored, so the quotes, pluses and
    /// names of a statement split across literals cannot hide it. The name is anything up to the key
    /// words, so a quoted name with a space and a name built by concatenation read the same way; group 1
    /// is a <c>USING INDEX</c> attach.
    /// </summary>
    private static readonly Regex ConstraintClause = new(
        @"\bADD\s+(?:CONSTRAINT\b.*?)?\b(?:UNIQUE|PRIMARY\s+KEY)\b(\s+USING\s+INDEX\b)?", Sql);

    private static readonly Regex ColumnClause = new(@"\bADD\s+(?!CONSTRAINT\b)", Sql);

    private static readonly Regex ColumnKey = new(@"\b(?:UNIQUE|PRIMARY\s+KEY)\b", Sql);

    private static readonly Regex TimestampPrefixed = new(@"^\d{14}_", RegexOptions.Compiled);

    private static readonly Regex SqlLiteral = new(
        "'[^']*'",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Comment = new(
        @"/\*.*?\*/|//[^\r\n]*|--[^\r\n]*",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static string Location() =>
        Path.Combine(RepoTree.Root, "src", "Infrastructure", "Nocturne.Infrastructure.Data.Migrations", "Migrations");
}
