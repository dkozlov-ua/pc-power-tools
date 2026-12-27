using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PcPowerTools.Core
{
    /// <summary>
    /// What an elevated command would use that a non-administrator can change. Before the
    /// service runs a command with administrator rights it finds the files and folders the
    /// command line names, the program each part of it starts (looked up as cmd.exe would, in
    /// the working folder and then PATH), and checks each one with <see cref="ProtectedPaths"/>.
    /// Any problem and the command is not run.
    ///
    /// It reads the command line, not what the programs it starts go on to do: it is a guard
    /// against the obvious way in (a tool, script or configuration in a folder of the user's),
    /// not proof that a command is safe. A script kept by the
    /// service (<see cref="ScriptFolder"/>) is the safe home for anything longer than a line.
    /// </summary>
    public static partial class ElevatedCommandCheck
    {
        private static readonly HashSet<string> Builtins = new(StringComparer.OrdinalIgnoreCase)
        {
            "assoc", "break", "call", "cd", "chdir", "cls", "color", "copy", "date", "del", "dir", "echo", "endlocal",
            "erase", "exit", "for", "ftype", "goto", "if", "md", "mkdir", "mklink", "move", "path", "pause", "popd",
            "prompt", "pushd", "rd", "rem", "ren", "rename", "rmdir", "set", "setlocal", "shift", "start", "time",
            "title", "type", "ver", "verify", "vol", "not", "exist", "else", "do", "in", "errorlevel", "defined",
        };

        private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "nul", "con", "prn", "aux", "com1", "com2", "com3", "com4", "lpt1", "lpt2", "lpt3",
        };

        /// <summary>
        /// Why <paramref name="command"/> may not run elevated, one reason per problem; empty when
        /// nothing it uses can be changed by a non-administrator. <paramref name="environment"/> is
        /// the one it would run with (for %VARIABLES%, PATH and PATHEXT), and
        /// <paramref name="workingDirectory"/> the folder it would start in.
        /// </summary>
        public static IReadOnlyList<string> Problems(string command, IReadOnlyDictionary<string, string> environment,
            string workingDirectory, Func<string, string?>? check = null)
        {
            check ??= ProtectedPaths.Check;
            var problems = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in UsedPaths(command, environment, workingDirectory))
            {
                if (!seen.Add(path)) continue;
                if (check(path) is { } problem) problems.Add(problem);
            }
            return problems;
        }

        /// <summary>The files and folders <paramref name="command"/> uses, as full paths. Internal for the tests.</summary>
        internal static IReadOnlyList<string> UsedPaths(string command, IReadOnlyDictionary<string, string> environment, string workingDirectory)
        {
            var paths = new List<string>();
            List<Token> tokens = Tokenize(Expand(command, environment));

            foreach (Token token in tokens)
            {
                if (token.IsOperator) continue;
                foreach (string candidate in PathsIn(token))
                    Add(paths, candidate, workingDirectory, mustExist: false);
            }

            foreach (List<Token> part in Parts(tokens))
            {
                int at = ProgramIndex(part);
                if (at >= 0 && Resolve(part[at].Text, environment, workingDirectory) is { } program)
                    Add(paths, program, workingDirectory, mustExist: true);

                // A relative file the line names (silent.ps1, Quiet.json) that is there.
                for (int i = 0; i < part.Count; i++)
                {
                    string text = part[i].Text;
                    if (part[i].IsOperator || LooksAbsolute(text) || text.StartsWith('-') || text.StartsWith('/')) continue;
                    if (!RelativeFile().IsMatch(text)) continue;
                    Add(paths, Path.Combine(workingDirectory, text), workingDirectory, mustExist: true);
                }
            }

            // Where a redirect writes (> file) is used too, unless it is a device or another stream (2>&1).
            for (int i = 0; i + 1 < tokens.Count; i++)
            {
                if (!IsRedirect(tokens[i]) || tokens[i].Text.EndsWith('&')) continue;
                Token target = tokens[i + 1];
                if (target.IsOperator || DeviceNames.Contains(target.Text)) continue;
                if (!LooksAbsolute(target.Text))
                    Add(paths, Path.Combine(workingDirectory, target.Text), workingDirectory, mustExist: false);
            }
            return paths;
        }

        private static void Add(List<string> paths, string candidate, string workingDirectory, bool mustExist)
        {
            string trimmed = candidate.Trim().TrimEnd(',', ';');
            if (trimmed.Length == 0) return;
            string full;
            try
            {
                full = ProtectedPaths.IsNetworkPath(trimmed) ? trimmed : Path.GetFullPath(trimmed, workingDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return;
            }
            if (mustExist && !File.Exists(full) && !Directory.Exists(full)) return;
            if (!paths.Contains(full, StringComparer.OrdinalIgnoreCase)) paths.Add(full);
        }

        /// <summary>Absolute paths in a token: all of a quoted one that is a path, or each one inside it.</summary>
        private static IEnumerable<string> PathsIn(Token token)
        {
            string text = token.Text;
            if (token.Quoted && LooksAbsolute(text.Trim()))
            {
                yield return text.Trim();
                yield break;
            }
            foreach (Match single in SingleQuoted().Matches(text))
            {
                if (LooksAbsolute(single.Groups[1].Value.Trim())) yield return single.Groups[1].Value.Trim();
            }
            string outside = SingleQuoted().Replace(text, " ");
            foreach (string piece in outside.Split([' ', '\t', '=', ',', ';', '"'], StringSplitOptions.RemoveEmptyEntries))
            {
                Match found = AbsoluteStart().Match(piece);
                if (found.Success) yield return piece[found.Index..];
            }
        }

        private static bool LooksAbsolute(string text) => AbsoluteStart().Match(text) is { Success: true, Index: 0 };

        /// <summary>The program a part of the line starts: its first word, or what follows <c>start</c> or <c>call</c>.</summary>
        private static int ProgramIndex(List<Token> part)
        {
            int at = 0;
            while (at < part.Count && part[at].Text == "@") at++;
            if (at >= part.Count) return -1;
            string first = part[at].Text.TrimStart('@');
            if (first.Equals("start", StringComparison.OrdinalIgnoreCase))
            {
                at++;
                if (at < part.Count && part[at].Quoted) at++;                                    // the window title
                while (at < part.Count && part[at].Text.StartsWith('/'))                        // its switches
                    at += part[at].Text.Equals("/d", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                return at < part.Count ? at : -1;
            }
            if (first.Equals("call", StringComparison.OrdinalIgnoreCase)) return at + 1 < part.Count ? at + 1 : -1;
            return Builtins.Contains(first) && !part[at].Quoted ? -1 : at;
        }

        /// <summary>Where cmd.exe would find <paramref name="program"/>: the working folder, then each folder of PATH, with PATHEXT.</summary>
        internal static string? Resolve(string program, IReadOnlyDictionary<string, string> environment, string workingDirectory)
        {
            if (string.IsNullOrWhiteSpace(program)) return null;
            if (LooksAbsolute(program)) return program;
            string[] extensions = Get(environment, "PATHEXT") is { Length: > 0 } pathext
                ? pathext.Split(';', StringSplitOptions.RemoveEmptyEntries)
                : [".COM", ".EXE", ".BAT", ".CMD"];
            bool hasPath = program.Contains('\\') || program.Contains('/');
            IEnumerable<string> folders = hasPath
                ? [workingDirectory]
                : new[] { workingDirectory }.Concat((Get(environment, "PATH") ?? string.Empty)
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            foreach (string folder in folders)
            {
                string baseName;
                try
                {
                    baseName = Path.GetFullPath(program, folder.Trim('"'));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }
                if (Path.HasExtension(baseName) && File.Exists(baseName)) return baseName;
                foreach (string extension in extensions)
                {
                    string candidate = baseName + extension.ToLowerInvariant();
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        private static string? Get(IReadOnlyDictionary<string, string> environment, string name)
        {
            foreach (var (key, value) in environment)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
            }
            return null;
        }

        /// <summary>%NAME% replaced as cmd.exe does; a name not set is left as typed.</summary>
        internal static string Expand(string command, IReadOnlyDictionary<string, string> environment) =>
            Variable().Replace(command, m => Get(environment, m.Groups[1].Value) ?? m.Value);

        internal readonly record struct Token(string Text, bool Quoted, bool IsOperator);

        /// <summary>
        /// The line as cmd.exe splits it: words, "quoted strings" (quotes removed), and the
        /// operators &amp; &amp;&amp; | || ( ) &lt; &gt; &gt;&gt; 2&gt; on their own. A ^ escapes the next character.
        /// </summary>
        internal static List<Token> Tokenize(string line)
        {
            var tokens = new List<Token>();
            var word = new StringBuilder();
            bool quoted = false, wasQuoted = false;

            void Flush()
            {
                if (word.Length > 0 || wasQuoted) tokens.Add(new Token(word.ToString(), wasQuoted, false));
                word.Clear();
                wasQuoted = false;
            }

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c == '"') quoted = false;
                    else word.Append(c);
                    continue;
                }
                switch (c)
                {
                    case '"':
                        if (word.Length > 0 && !wasQuoted) Flush();
                        quoted = true;
                        wasQuoted = true;
                        break;
                    case '^' when i + 1 < line.Length:
                        word.Append(line[++i]);
                        break;
                    case ' ' or '\t' or '\r' or '\n':
                        Flush();
                        break;
                    case '&' or '|' or '(' or ')' or '<' or '>':
                    {
                        bool redirectsStream = c == '>' && word.Length == 1 && char.IsAsciiDigit(word[0]) && !wasQuoted;
                        if (!redirectsStream) Flush();
                        string op = redirectsStream ? word + ">" : c.ToString();
                        word.Clear();
                        if (i + 1 < line.Length && line[i + 1] == c && c is '&' or '|' or '>') op += line[++i];
                        if (i + 1 < line.Length && line[i + 1] == '&' && c == '>') op += line[++i];
                        tokens.Add(new Token(op, false, true));
                        break;
                    }
                    default:
                        if (wasQuoted) Flush();
                        word.Append(c);
                        break;
                }
            }
            Flush();
            return tokens;
        }

        /// <summary>The commands of a line, split at &amp;, &amp;&amp;, |, || and parentheses; redirects and their targets left out.</summary>
        private static IEnumerable<List<Token>> Parts(List<Token> tokens)
        {
            var part = new List<Token>();
            for (int i = 0; i < tokens.Count; i++)
            {
                Token token = tokens[i];
                if (IsRedirect(token))
                {
                    i++; // its target (a file, or the stream of 2>&1), not a word of the command
                    continue;
                }
                if (token.IsOperator)
                {
                    if (part.Count > 0) yield return part;
                    part = [];
                    continue;
                }
                part.Add(token);
            }
            if (part.Count > 0) yield return part;
        }

        private static bool IsRedirect(Token token) =>
            token.IsOperator && (token.Text.Contains('>', StringComparison.Ordinal) || token.Text == "<");

        [GeneratedRegex(@"%([^%\s]+)%", RegexOptions.CultureInvariant)]
        private static partial Regex Variable();

        [GeneratedRegex(@"'([^']*)'", RegexOptions.CultureInvariant)]
        private static partial Regex SingleQuoted();

        // A drive path (C:\, C:/, but not the s:// of https://) or a UNC path.
        [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]|\\\\[^\\?.]", RegexOptions.CultureInvariant)]
        private static partial Regex AbsoluteStart();

        // A relative file name with an extension: silent.ps1, tools\fan.exe, Quiet.json.
        [GeneratedRegex(@"^[^\s*?<>|:""]+\.[A-Za-z0-9]{1,8}$", RegexOptions.CultureInvariant)]
        private static partial Regex RelativeFile();

    }
}
