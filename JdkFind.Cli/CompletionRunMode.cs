using System.CommandLine.StaticCompletions;

namespace JdkFind.Cli;

/// <summary>
///     Run-mode completion — <c>jdkfind [version] -- &lt;command&gt;</c>.
///     The words after <c>--</c> are a standalone command line handed to the
///     selected installation, so they belong to that command, not to jdkfind:
///     once the command word stands, the line is re-anchored on it and the
///     command's own completion takes over (the way sudo does it). Only the
///     completion context is re-anchored, so a completer that rebuilds its words
///     from the whole line still sees the original invocation.
///     <para>
///         The generated scripts stop at the command word — the framework has no
///         notion of "complete this as another command" — so each shell gets a
///         small dispatcher wrapped around the generated entry point: the
///         generated function keeps every other position, and the dispatcher only
///         takes over once <c>--</c> and a command word are on the line.
///     </para>
/// </summary>
internal static class CompletionRunMode
{
    /// <summary>
    ///     Wraps the generated script for <paramref name="shell" /> so run mode
    ///     delegates to the child command. The script has already been renamed to
    ///     the installed command name and normalized to LF.
    /// </summary>
    internal static string Wrap(string shell, string script) => shell switch
    {
        ShellNames.Bash => script + BashDispatcher,
        ShellNames.Zsh => script + ZshDispatcher,
        ShellNames.Fish => script + FishDispatcher,
        ShellNames.PowerShell => RenameGeneratedBlock(script) + PowerShellDispatcher,
        _ => script,
    };

    /// <summary>
    ///     bash: the generated script ends with <c>complete -F _jdkfind jdkfind</c>;
    ///     registering the dispatcher afterwards replaces it, and the dispatcher
    ///     calls the generated function for everything but run mode.
    /// </summary>
    private const string BashDispatcher = """


        # Run mode: 'jdkfind [version] -- <command>'. Once the command word
        # stands, re-anchor the completion on it and invoke that command's own
        # completion function — a -W word list or -C command carries its
        # candidates inline and cannot be delegated, so those fall back to file
        # names, as does a command with no completer at all.
        _jdkfind_run_mode() {
            local i dd=-1 cur prev run_cmd spec func
            cur="${COMP_WORDS[COMP_CWORD]}"
            prev="${COMP_WORDS[COMP_CWORD - 1]}"
            for ((i = 1; i < COMP_CWORD; i++)); do
                if [[ ${COMP_WORDS[i]} == -- ]]; then
                    dd=$i
                    break
                fi
            done
            if ((dd < 0 || COMP_CWORD <= dd + 1)); then
                _jdkfind
                return
            fi
            run_cmd="${COMP_WORDS[dd + 1]}"
            spec="$(complete -p "$run_cmd" 2>/dev/null)" || spec=
            func=
            if [[ $spec != *" -W "* && $spec != *" -C "* ]]; then
                local -a spec_words
                read -r -a spec_words <<<"$spec"
                for ((i = 0; i < ${#spec_words[@]} - 1; i++)); do
                    if [[ ${spec_words[i]} == -F ]]; then
                        func="${spec_words[i + 1]}"
                        break
                    fi
                done
            fi
            COMPREPLY=()
            if [[ -n $func ]] && declare -F "$func" >/dev/null; then
                COMP_WORDS=("${COMP_WORDS[@]:dd+1}")
                COMP_CWORD=$((COMP_CWORD - dd - 1))
                "$func" "$run_cmd" "$cur" "$prev"
                return
            fi
            while IFS= read -r w; do
                [[ $w == "$cur"* ]] && COMPREPLY+=("$w")
            done < <(compgen -f -- "$cur")
        }

        complete -F _jdkfind_run_mode jdkfind
        """;

    /// <summary>
    ///     zsh: <c>compdef</c> after the generated header re-registers the
    ///     command, and <c>_normal</c> dispatches into the child command's
    ///     completion once the words are re-anchored (sudo-style).
    /// </summary>
    private const string ZshDispatcher = """


        # Run mode: 'jdkfind [version] -- <command>'. Once the command word
        # stands, re-anchor the words on it and let _normal dispatch into that
        # command's own completion.
        _jdkfind_run_mode() {
            local -i i dd=0
            for ((i = 2; i <= CURRENT; i++)); do
                if [[ $words[i] == -- ]]; then
                    dd=$i
                    break
                fi
            done
            if ((dd == 0 || CURRENT <= dd + 1)); then
                _jdkfind
                return
            fi
            words=("${(@)words[dd+1,-1]}")
            CURRENT=$((CURRENT - dd))
            _normal
        }

        compdef _jdkfind_run_mode jdkfind
        """;

    /// <summary>
    ///     fish: the generated registration is replaced by one dispatcher that
    ///     calls the generated function, or — past the command word — asks fish
    ///     itself to complete the child's line (<c>complete -C</c>), which is
    ///     how a fish completion reaches another command's completions.
    /// </summary>
    private const string FishDispatcher = """


        # Run mode: 'jdkfind [version] -- <command>'. Once the command word
        # stands, hand the rest of the line to fish's own completion for it.
        function __jdkfind_run_mode
            set -l tail
            set -l past 0
            for token in (commandline -opc)
                if test $past -eq 1
                    set -a tail $token
                else if test "$token" = --
                    set past 1
                end
            end
            if test (count $tail) -eq 0
                _jdkfind
                return
            end
            set -l line (string join ' ' -- (string escape -- $tail) (string escape -- (commandline -ct)))
            complete -C "$line"
        end

        complete -c jdkfind -e
        complete -c jdkfind -f -a '(__jdkfind_run_mode)'
        """;

    /// <summary>
    ///     PowerShell: the generated completer is kept under
    ///     <c>$jdkfindGenerated</c> and a wrapper dispatches run mode to a nested
    ///     <c>TabExpansion2</c> over the child's text, preserving the user's
    ///     quoting because the text is taken verbatim from after <c>--</c>.
    /// </summary>
    private const string PowerShellDispatcher = """


        # Run mode: 'jdkfind [version] -- <command>'. Once the command word
        # stands, the child's text after '--' is completed on its own terms by a
        # nested TabExpansion2, which dispatches to that command's registered
        # completer (file names as the fallback).
        Register-ArgumentCompleter -Native -CommandName 'jdkfind' -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)

            $elements = @($commandAst.CommandElements)
            $ddIndex = -1
            for ($i = 0; $i -lt $elements.Count; $i++) {
                if ($elements[$i].Extent.Text -eq '--') {
                    $ddIndex = $i
                    break
                }
            }
            if ($ddIndex -lt 0) {
                return & $jdkfindGenerated $wordToComplete $commandAst $cursorPosition
            }

            # The word being completed is not part of the command line yet, so
            # only words that stand count towards "the command has been named".
            $after = 0
            for ($i = $ddIndex + 1; $i -lt $elements.Count; $i++) {
                if ($elements[$i].Extent.Text -eq $wordToComplete) {
                    break
                }
                $after++
            }
            if ($after -eq 0) {
                return & $jdkfindGenerated $wordToComplete $commandAst $cursorPosition
            }

            $ddEnd = $elements[$ddIndex].Extent.EndOffset
            $start = $commandAst.Extent.StartOffset
            $tail = $commandAst.Extent.Text.Substring($ddEnd - $start)
            $nested = TabExpansion2 -inputScript $tail -cursorColumn ($cursorPosition - $ddEnd)
            return @($nested.CompletionMatches)
        }
        """;

    /// <summary>
    ///     Moves the generated PowerShell completer into a variable so the
    ///     dispatcher above can call it; the registration keyword is the only
    ///     occurrence in the script, and the trailing brace closes the block.
    /// </summary>
    private static string RenameGeneratedBlock(string script) => script.Replace(
        "Register-ArgumentCompleter -Native -CommandName 'jdkfind' -ScriptBlock {",
        "$jdkfindGenerated = {",
        StringComparison.Ordinal);
}
