using System.CommandLine;

namespace Sharpite.Cli;

/// <summary>Generates shell adapters and reads completion candidates from the current CLI command model.</summary>
internal static class ShellCompletion
{
    internal const string Request = "__complete";
    private const string CommandName = "completions";
    private const string ShellOptionName = "--shell";
    private static readonly Dictionary<string, string> Scripts = new(StringComparer.Ordinal)
    {
        ["bash"] = Bash,
        ["elvish"] = Elvish,
        ["fish"] = Fish,
        ["powershell"] = PowerShell,
        ["zsh"] = Zsh
    };
    private static readonly string[] Shells = Scripts.Keys.ToArray();

    internal static Command Create()
    {
        var shell = new Argument<string>("shell") { Arity = ArgumentArity.ZeroOrOne };
        var shellOption = new Option<string>(ShellOptionName, "-s") { Description = "Select a shell." };
        shell.AcceptOnlyFromAmong(Shells);
        shellOption.AcceptOnlyFromAmong(Shells);

        var command = new Command(CommandName, "Print a shell completion script to standard output.") { shell, shellOption };
        command.Validators.Add(result =>
        {
            if ((result.GetValue(shell) is null) == (result.GetValue(shellOption) is null))
                result.AddError("Specify one shell, either as an argument or with --shell.");
        });
        command.SetAction(result =>
        {
            var script = Scripts[result.GetValue(shellOption) ?? result.GetRequiredValue(shell)];
            Console.Write(script.ReplaceLineEndings("\n"));
            Console.Write('\n');
        });
        return command;
    }

    internal static void WriteCandidates(RootCommand root, string prefix, string[] previous)
    {
        foreach (var candidate in GetCandidates(root, prefix, previous)
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
        {
            Console.Write(candidate);
            Console.Write('\n');
        }
    }

    private static IEnumerable<string> GetCandidates(RootCommand root, string prefix, string[] previous)
    {
        var path = new List<Command> { root };
        var current = (Command)root;
        Option? waitingForValue = null;
        var shellProvided = false;
        long positionalCount = 0;
        foreach (var word in previous)
        {
            if (word == "--") return [];

            if (waitingForValue is not null)
            {
                shellProvided |= waitingForValue.Name == ShellOptionName;
                waitingForValue = null;
                continue;
            }

            var separator = OptionSeparator(word);
            var name = separator >= 0 ? word[..separator] : word;
            var option = VisibleOptions(path).FirstOrDefault(option => OptionNames(option).Contains(name));
            if (option is not null)
            {
                if (separator < 0 && option.Arity.MinimumNumberOfValues > 0) waitingForValue = option;
                shellProvided |= separator >= 0 && option.Name == ShellOptionName;
                continue;
            }

            var child = current.Subcommands.FirstOrDefault(command => !command.Hidden && CommandNames(command).Contains(word));
            if (child is not null)
            {
                path.Add(child);
                current = child;
                positionalCount = 0;
                continue;
            }

            // Positional inputs (for example, the source PNG for icons) can precede later options.
            if (!word.StartsWith('-') && positionalCount < current.Arguments.Sum(argument => (long)argument.Arity.MaximumNumberOfValues))
            {
                if (current.Name == CommandName)
                {
                    if (shellProvided || !Shells.Contains(word)) return [];
                    shellProvided = true;
                }
                positionalCount++;
            }
            else if (current.TreatUnmatchedTokensAsErrors) return [];
        }

        if (waitingForValue is not null) return waitingForValue.Name == ShellOptionName ? Shells : [];

        var prefixSeparator = OptionSeparator(prefix);
        var options = VisibleOptions(path).ToArray();
        if (prefixSeparator >= 0)
        {
            var optionPrefix = prefix[..prefixSeparator];
            return !shellProvided && options.Any(option => option.Name == ShellOptionName && OptionNames(option).Contains(optionPrefix))
                ? Shells.Select(shell => prefix[..(prefixSeparator + 1)] + shell)
                : [];
        }

        var subcommands = current.Subcommands.Where(command => !command.Hidden).SelectMany(CommandNames);
        var optionNames = options.Where(option => !shellProvided || option.Name != ShellOptionName).SelectMany(OptionNames);
        var arguments = current.Name == CommandName && !shellProvided ? Shells : [];
        return subcommands.Concat(optionNames).Concat(arguments);
    }

    private static int OptionSeparator(string word) => word.StartsWith('-') ? word.AsSpan().IndexOfAny('=', ':') : -1;

    private static IEnumerable<Option> VisibleOptions(List<Command> path) => path
        .SelectMany((command, index) => command.Options.Where(option => !option.Hidden && (option.Recursive || index == path.Count - 1)));

    private static IEnumerable<string> CommandNames(Command command) => command.Aliases.Prepend(command.Name);

    private static IEnumerable<string> OptionNames(Option option) => option.Aliases.Prepend(option.Name);

    // The leading x keeps an empty prefix intact when a shell launches a native command.
    private const string Bash = """
        # Bash completion for Sharpite. Source this file in an interactive Bash session.
        _sharpite_complete() {
            local prefix="${COMP_WORDS[COMP_CWORD]}" candidate attached='' separator=$COMP_CWORD
            local previous_count=$((COMP_CWORD - 1))
            COMPREPLY=()
            # Readline can make the separator and its value separate words.
            if [[ "$prefix" != [=:] ]]; then
                separator=$((separator - 1))
            fi
            if (( separator >= 2 )) && [[ "${COMP_WORDS[separator]}" == [=:] && "${COMP_WORDS[separator-1]}" == -* ]]; then
                local option_prefix="${COMP_WORDS[separator-1]}${COMP_WORDS[separator]}"
                local value="$prefix"
                [[ "$prefix" == [=:] ]] && value=''
                if [[ "${COMP_LINE:0:COMP_POINT}" == *"$option_prefix$value" ]]; then
                    attached="$option_prefix"
                    prefix="$attached$value"
                    previous_count=$((separator - 2))
                fi
            fi
            while IFS= read -r candidate; do
                COMPREPLY+=("${candidate#"$attached"}")
            done < <(sharpite __complete "x$prefix" "${COMP_WORDS[@]:1:previous_count}" 2>/dev/null)
        }
        complete -o default -F _sharpite_complete sharpite
        """;

    private const string Zsh = """
        #compdef sharpite
        _sharpite() {
            local output
            output=$(sharpite __complete "x$PREFIX" "${(@)words[2,CURRENT-1]}" </dev/null 2>/dev/null)
            if [[ -n "$output" ]]; then
                compadd -- "${(@f)output}"
            else
                _files
            fi
        }
        if [[ "${funcstack[1]}" == _sharpite ]]; then
            _sharpite "$@"
        else
            compdef _sharpite sharpite
        fi
        """;

    private const string Fish = """
        # Fish completion for Sharpite.
        function __sharpite_complete
            set -l previous (commandline -opc)
            set -l prefix (commandline -ct)
            sharpite __complete "x$prefix" $previous[2..-1] 2>/dev/null
        end
        complete -c sharpite -a '(__sharpite_complete)'
        """;

    private const string PowerShell = """
        # PowerShell completion for Sharpite. Dot-source this file in a PowerShell session.
        Register-ArgumentCompleter -Native -CommandName sharpite,sharpite.exe -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $prefix = [string]$wordToComplete
            $previous = @(
                $commandAst.CommandElements | Select-Object -Skip 1 | ForEach-Object {
                    if ($_.Extent.EndOffset -le ($cursorPosition - $prefix.Length)) {
                        if ($_ -is [System.Management.Automation.Language.StringConstantExpressionAst]) { $_.Value }
                        else { $_.Extent.Text }
                    }
                }
            )
            sharpite __complete "x$prefix" @previous 2>$null | ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
            }
        }
        """;

    private const string Elvish = """
        # Elvish completion for Sharpite.
        set edit:completion:arg-completer[sharpite] = {|@words|
            var previous = $words[1..-1]
            var candidates = [(sharpite __complete x$words[-1] $@previous)]
            if (> (count $candidates) 0) {
                put $@candidates
            } else {
                edit:complete-filename $words[-1]
            }
        }
        """;
}
