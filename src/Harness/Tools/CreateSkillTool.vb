Imports System.ComponentModel
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports Harness.SkillSystem
Imports Microsoft.VisualBasic.CommandLine.Reflection

Namespace Tools

    ''' <summary>
    ''' Tool "create_skill": author a new skill package (a folder holding a
    ''' <c>SKILL.md</c> plus the optional files the skill ships) inside a
    ''' skills root.
    ''' 
    ''' The tool is the write side of <see cref="SkillManager"/>: after the
    ''' files are on disk it scans the root again and only reports success
    ''' when the skill system really recognises the result - a non empty
    ''' front matter <c>name</c> that equals the requested one and a parsed
    ''' <c>## Execution Flow</c> section. When that check fails every written
    ''' file is rolled back, so a failed call never leaves a half usable skill
    ''' behind.
    ''' 
    ''' The skills root is only read from the constructor. The default is
    ''' <c>&lt;workspace&gt;\.harness\skills</c> (the same folder
    ''' <see cref="BackgroundJobManager"/> uses); a host that keeps skills
    ''' somewhere else - the desktop workbench uses its global
    ''' <c>%LOCALAPPDATA%</c> folder - passes that path explicitly.
    ''' 
    ''' Every write is gated by the owning <see cref="Sandbox"/> exactly like
    ''' <see cref="WriteTool"/>: the target folder is the single authorized
    ''' operation, and the caller may retry once with a
    ''' <c>sandbox_permissions</c> mode plus a justification.
    ''' </summary>
    Public Class CreateSkillTool

        ''' <summary>Largest single file the tool accepts through <c>files</c>.</summary>
        Public Const MaxFileBytes As Long = 200 * 1024

        ''' <summary>Largest total payload accepted through <c>files</c>.</summary>
        Public Const MaxTotalBytes As Long = 1024 * 1024

        ''' <summary>Longest accepted skill name.</summary>
        Public Const MaxNameLength As Integer = 64

        ''' <summary>
        ''' <see cref="SkillDefinition.BodyInjectionBudget"/>: a longer body
        ''' is truncated when the skill is loaded, so the tool only warns.
        ''' </summary>
        Private Const BodyInjectionBudget As Integer = 48000

        ''' <summary>Windows device names a folder must not use.</summary>
        Private Shared ReadOnly ReservedNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
            "con", "prn", "aux", "nul",
            "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
        }

        ''' <summary>Extensions a shipped file may use: text the model can author.</summary>
        Private Shared ReadOnly AllowedExtensions As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
            ".md", ".txt", ".json", ".yaml", ".yml", ".csv",
            ".py", ".ps1", ".sh", ".bat", ".cmd", ".js", ".mjs", ".cjs", ".r", ".rb"
        }

        Private ReadOnly _sandbox As Sandbox
        Private ReadOnly _skillsRoot As String

        ''' <param name="sandbox">The sandbox that authorizes the write of the new skill folder.</param>
        Public Sub New(sandbox As Sandbox)
            Me.New(sandbox, Nothing)
        End Sub

        ''' <param name="sandbox">The sandbox that authorizes the write of the new skill folder.</param>
        ''' <param name="skillsRoot">
        ''' Absolute skills root the new skill is written into; a relative path
        ''' is resolved against the workspace. Empty selects
        ''' <c>&lt;workspace&gt;\.harness\skills</c>.
        ''' </param>
        Public Sub New(sandbox As Sandbox, skillsRoot As String)
            If sandbox Is Nothing Then
                Throw New ArgumentNullException(NameOf(sandbox))
            End If

            _sandbox = sandbox

            Dim root As String = If(String.IsNullOrWhiteSpace(skillsRoot),
                                    Path.Combine(sandbox.Workspace, Sandbox.ArtifactFolder, "skills"),
                                    sandbox.ResolvePath(skillsRoot))

            _skillsRoot = TrimPath(root)
        End Sub

        ''' <summary>The skills root the tool writes into (absolute).</summary>
        Public ReadOnly Property SkillsRoot As String
            Get
                Return _skillsRoot
            End Get
        End Property

        ''' <summary>
        ''' Create (or replace) one skill package: a folder with
        ''' <c>SKILL.md</c> carrying YAML front matter and the four well known
        ''' sections, plus the optional files passed through <c>files</c>.
        ''' </summary>
        ''' <param name="skill_name">
        ''' The front matter name and the folder name: lower case ascii
        ''' letters, digits, '-' and '.' only, for example
        ''' "weekly-csv-report". It must not end with "-shared" because such
        ''' a package is treated as an internal dependency and hidden from the
        ''' router.
        ''' </param>
        ''' <param name="description">
        ''' One factual line telling the router when this skill applies. It is
        ''' the only signal the skill router sees, so name the user goals and
        ''' the trigger words.
        ''' </param>
        ''' <param name="execution_flow">
        ''' Markdown body of "## Execution Flow": numbered steps, each stating
        ''' what it does, what it reads and what it produces.
        ''' </param>
        ''' <param name="input_spec">Markdown body of "## Input Specification", optional.</param>
        ''' <param name="output_spec">Markdown body of "## Output Specification", optional.</param>
        ''' <param name="constraints">Markdown body of "## Constraints", optional.</param>
        ''' <param name="tags">Comma separated tags, for example "csv, reporting".</param>
        ''' <param name="version">Version string written into the front matter. Defaults to "1.0.0".</param>
        ''' <param name="author">Author written into the front matter, optional.</param>
        ''' <param name="files">
        ''' Optional JSON array encoded as a string, each entry holding a
        ''' relative path and the full text of that file, for example
        ''' [{"path":"references/usage.md","content":"..."}]. Text
        ''' extensions only, at most 200 KB per file and 1 MB in total; the
        ''' paths may not escape the skill folder or overwrite SKILL.md.
        ''' </param>
        ''' <param name="mode">
        ''' "create" (the default) refuses to touch an existing skill of the
        ''' same name; "replace" overwrites it after keeping a backup and
        ''' restores that backup when the new content does not validate.
        ''' </param>
        ''' <param name="sandbox_permissions">
        ''' The narrowest wider sandbox mode for a one-shot retry of the exact
        ''' operation the sandbox just denied; the retry asks the user for
        ''' approval. Either "workspace-write" (target inside the workspace) or
        ''' "danger-full-access" (target outside it). Leave empty unless the
        ''' sandbox denied the operation.
        ''' </param>
        ''' <param name="justification">
        ''' Required with sandbox_permissions: one sentence for the user
        ''' explaining why this exact write needs the wider access. Use the
        ''' language of the user's current request.
        ''' </param>
        <Description("Create a skill package (SKILL.md plus optional files) inside the harness skills folder and verify that the skill system recognises it. Use it when the user asks to turn a workflow into a reusable skill. The call is rolled back when the result does not parse, and mode=""replace"" overwrites an existing skill of the same name.")>
        <ExportAPI("create_skill")>
        Public Function create_skill(
            <Argument("skill_name", Description:="The front matter name and the folder name: lower case ascii letters, digits, '-' and '.' only, e.g. 'weekly-csv-report'. It must not end with '-shared'.")> skill_name As String,
            <Argument("description", Description:="One factual line telling the router when this skill applies; it is the only signal the router sees, so name the user goals and the trigger words.")> description As String,
            <Argument("execution_flow", Description:="Markdown body of the '## Execution Flow' section: numbered steps, each stating what it does, what it reads and what it produces.")> execution_flow As String,
            <Argument("input_spec", Description:="Optional markdown body of the '## Input Specification' section.")> Optional input_spec As String = Nothing,
            <Argument("output_spec", Description:="Optional markdown body of the '## Output Specification' section.")> Optional output_spec As String = Nothing,
            <Argument("constraints", Description:="Optional markdown body of the '## Constraints' section.")> Optional constraints As String = Nothing,
            <Argument("tags", Description:="Optional comma separated tags, e.g. ""csv, reporting"".")> Optional tags As String = Nothing,
            <Argument("version", Description:="Optional version string written into the front matter. Defaults to 1.0.0.")> Optional version As String = Nothing,
            <Argument("author", Description:="Optional author written into the front matter.")> Optional author As String = Nothing,
            <Argument("files", Description:="Optional JSON array encoded as a string, each entry {""path"":""references/usage.md"",""content"":""...""}. Text extensions only, at most 200 KB per file; paths may not escape the skill folder or overwrite SKILL.md.")> Optional files As String = Nothing,
            <Argument("mode", Description:="""create"" (the default) refuses to touch an existing skill of the same name; ""replace"" overwrites it after keeping a backup.")> Optional mode As String = Nothing,
            <Argument("sandbox_permissions", Description:="The narrowest wider sandbox mode for a one-shot retry of the exact operation the sandbox just denied; the retry asks the user for approval. One of ""workspace-write"" (target inside the workspace) or ""danger-full-access"" (target outside it). Leave empty unless the sandbox denied the operation.")> Optional sandbox_permissions As String = Nothing,
            <Argument("justification", Description:="Required with sandbox_permissions: one sentence for the user explaining why this exact write needs the wider access. Use the language of the user's current request.")> Optional justification As String = Nothing
        ) As String
            Dim reason As String = Nothing
            Dim name As String = NormalizeName(skill_name, reason)

            If name Is Nothing Then
                Return "Error: " & reason
            End If

            Dim summary As String = SingleLine(description)

            If summary.Length = 0 Then
                Return "Error: 'description' is required; it is the only signal the skill router sees."
            End If

            Dim flow As String = NormalizeBlock(execution_flow)

            If flow.Length = 0 Then
                Return "Error: 'execution_flow' is required; describe the numbered steps the model must follow."
            End If

            Dim kind As String = If(String.IsNullOrWhiteSpace(mode), "create", mode.Trim().ToLowerInvariant())

            If kind <> "create" AndAlso kind <> "replace" Then
                Return "Error: 'mode' must be either ""create"" or ""replace""."
            End If

            Dim versionText As String = If(String.IsNullOrWhiteSpace(version), "1.0.0", version.Trim())

            If Not IsToken(versionText) Then
                Return $"Error: 'version' must use letters, digits, '.', '-' or '_' only, got '{versionText}'."
            End If

            Dim authorText As String = SingleLine(author)
            Dim tagList As List(Of String) = ParseTags(tags)
            Dim inputText As String = NormalizeBlock(input_spec)
            Dim outputText As String = NormalizeBlock(output_spec)
            Dim constraintText As String = NormalizeBlock(constraints)

            Dim requested As String = Path.Combine(_skillsRoot, name)
            Dim folderPath As String = Nothing
            Dim denied As String = _sandbox.ResolveAndAuthorize(requested, SandboxOperation.Write, folderPath)

            If denied IsNot Nothing Then
                ' No escalation asked for (or no path to escalate: an
                ' unresolvable path leaves folderPath empty): report the
                ' denial as it is.
                If String.IsNullOrWhiteSpace(sandbox_permissions) OrElse folderPath Is Nothing Then
                    Return denied
                End If

                Dim escalated As String = _sandbox.AuthorizeEscalation(
                    SandboxOperation.Write, folderPath, sandbox_permissions, justification)

                If escalated IsNot Nothing Then
                    Return escalated
                End If
            End If

            Dim existed As Boolean = Directory.Exists(folderPath)

            If existed AndAlso kind = "create" Then
                Return $"Error: the skill '{name}' already exists at '{folderPath}'. Pass mode=""replace"" to overwrite it, or choose another skill_name."
            End If

            Dim shipped As List(Of SkillFile) = ParseFiles(files, folderPath, reason)

            If shipped Is Nothing Then
                Return "Error: " & reason
            End If

            Dim skillMd As String = ComposeSkillMarkdown(name, summary, versionText, authorText, tagList,
                                                        flow, inputText, outputText, constraintText)

            Dim warnings As New List(Of String)()

            If skillMd.Length > BodyInjectionBudget Then
                Call warnings.Add($"the SKILL.md body is {skillMd.Length} characters, above the {BodyInjectionBudget} character injection budget; the tail is truncated when the skill is loaded.")
            End If

            Dim backup As String = Nothing
            Dim written As New List(Of String)()

            Try
                If existed Then
                    backup = NewBackupFolder(name)
                    Call Directory.CreateDirectory(Path.GetDirectoryName(backup))
                    Call Directory.Move(folderPath, backup)
                End If

                Call Directory.CreateDirectory(folderPath)
                Call TextFileUtils.WriteAllText(Path.Combine(folderPath, "SKILL.md"), skillMd, False)

                For Each file In shipped
                    Dim target As String = Path.Combine(folderPath, file.RelativePath)
                    Dim parent As String = Path.GetDirectoryName(target)

                    If Not String.IsNullOrEmpty(parent) AndAlso Not Directory.Exists(parent) Then
                        Call Directory.CreateDirectory(parent)
                    End If

                    Call TextFileUtils.WriteAllText(target, file.Content, False)
                    Call written.Add(file.RelativePath)
                Next
            Catch ex As Exception
                Call Rollback(folderPath, backup)
                Return $"Error: cannot write the skill '{name}' into '{folderPath}': {ex.Message}"
            End Try

            ' The written package is only accepted when the skill system can
            ' read it back: a non empty front matter name equal to the
            ' requested one plus a parsed execution flow section.
            Dim scanError As String = Nothing
            Dim recognized As Boolean = False

            Try
                Dim manager As New SkillManager(_skillsRoot)

                Call manager.ScanSkills()

                Dim metadata As SkillMetadata = manager.GetMetadata(name)

                If metadata IsNot Nothing AndAlso String.Equals(metadata.Name, name, StringComparison.Ordinal) AndAlso
                   Not String.IsNullOrWhiteSpace(metadata.Description) Then

                    Dim definition As SkillDefinition = manager.LoadFullSkill(name)

                    recognized = definition IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(definition.ExecutionFlow)
                End If
            Catch ex As Exception
                scanError = ex.Message
            End Try

            If Not recognized Then
                Call Rollback(folderPath, backup)

                Dim detail As String = If(scanError, "the front matter name or the execution flow section could not be parsed")

                Return $"Error: the written skill '{name}' was not recognised by the skill system ({detail}), so it was removed again."
            End If

            If backup IsNot Nothing Then
                Try
                    Call Directory.Delete(backup, True)
                    Call PruneEmptyBackupRoot(backup)
                Catch ex As Exception
                    Call warnings.Add($"the previous version could not be removed from '{backup}': {ex.Message}")
                End Try
            End If

            Dim resources As Integer = 0

            Try
                resources = New SkillManager(_skillsRoot).EnumerateResources(name).Count
            Catch
            End Try

            Dim payload = New With {
                .success = True,
                .skill = name,
                .folder = folderPath,
                .recognized = True,
                .mode = kind,
                .files = written,
                .sections = New With {
                    .executionFlow = flow.Length,
                    .inputSpec = inputText.Length,
                    .outputSpec = outputText.Length,
                    .constraints = constraintText.Length
                },
                .resources = resources,
                .warnings = warnings,
                .hint = "call list_skills to see the new skill now; the skill folder is shared by every later session"
            }

            Return JsonSerializer.Serialize(payload)
        End Function

        ' ========================================================================
        ' input helpers
        ' ========================================================================

        ''' <summary>A file the new skill ships, already validated.</summary>
        Private Class SkillFile

            Public Property RelativePath As String

            Public Property Content As String

        End Class

        ''' <summary>
        ''' Validate the skill name and return it unchanged, or Nothing with
        ''' the reason set when it cannot be used as a folder name.
        ''' </summary>
        Private Shared Function NormalizeName(raw As String, ByRef reason As String) As String
            reason = Nothing

            Dim text As String = If(raw, "").Trim()

            If text.Length = 0 Then
                reason = "'skill_name' is required."
                Return Nothing
            End If

            If text.Length > MaxNameLength Then
                reason = $"'skill_name' must be at most {MaxNameLength} characters long."
                Return Nothing
            End If

            For Each c As Char In text
                If Not IsNameChar(c) Then
                    reason = $"'{text}' is not a valid skill name: use lower case ascii letters, digits, '-' and '.' only (e.g. 'weekly-csv-report')."
                    Return Nothing
                End If
            Next

            If text.StartsWith("."c) OrElse text.EndsWith("."c) OrElse text.Contains("..") Then
                reason = $"'{text}' is not a valid skill name: it may not start or end with '.', nor contain '..'."
                Return Nothing
            End If

            If text.EndsWith("-shared", StringComparison.OrdinalIgnoreCase) OrElse
               text.EndsWith("_shared", StringComparison.OrdinalIgnoreCase) Then

                reason = $"'{text}' is not a valid skill name: names ending with '-shared' are treated as internal support packages and hidden from the router."
                Return Nothing
            End If

            If ReservedNames.Contains(text) Then
                reason = $"'{text}' is a reserved Windows device name and cannot be used as a folder name."
                Return Nothing
            End If

            Return text
        End Function

        Private Shared Function IsNameChar(c As Char) As Boolean
            If c >= "a"c AndAlso c <= "z"c Then Return True
            If c >= "0"c AndAlso c <= "9"c Then Return True

            Return c = "-"c OrElse c = "."c OrElse c = "_"c
        End Function

        ''' <summary>True for a version-like token: letters, digits, '.', '-' and '_'.</summary>
        Private Shared Function IsToken(text As String) As Boolean
            If String.IsNullOrEmpty(text) Then
                Return False
            End If

            For Each c As Char In text
                If Not (Char.IsLetterOrDigit(c) AndAlso c < ChrW(128)) AndAlso
                   c <> "."c AndAlso c <> "-"c AndAlso c <> "_"c Then

                    Return False
                End If
            Next

            Return True
        End Function

        ''' <summary>Fold every whitespace run into one space and trim.</summary>
        Private Shared Function SingleLine(text As String) As String
            If String.IsNullOrEmpty(text) Then
                Return ""
            End If

            Dim sb As New StringBuilder(text.Length)
            Dim pendingSpace As Boolean = False

            For Each c As Char In text
                If Char.IsWhiteSpace(c) Then
                    pendingSpace = sb.Length > 0
                Else
                    If pendingSpace Then
                        Call sb.Append(" "c)
                    End If

                    pendingSpace = False
                    Call sb.Append(c)
                End If
            Next

            Return sb.ToString().Trim()
        End Function

        ''' <summary>Normalise line endings, trim, and return the empty string for Nothing.</summary>
        Private Shared Function NormalizeBlock(text As String) As String
            If text Is Nothing Then
                Return ""
            End If

            Return text.Replace(vbCrLf, vbLf).Replace(vbCr, vbLf).Trim()
        End Function

        Private Shared Function ParseTags(text As String) As List(Of String)
            Dim result As New List(Of String)()

            If String.IsNullOrWhiteSpace(text) Then
                Return result
            End If

            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            For Each part As String In text.Split(New Char() {","c, ";"c, vbCr, vbLf}, StringSplitOptions.RemoveEmptyEntries)
                Dim sb As New StringBuilder()

                For Each c As Char In part.Trim().Trim(""""c, "'"c)
                    If Char.IsLetterOrDigit(c) OrElse c = "-"c OrElse c = "."c OrElse c = "_"c Then
                        Call sb.Append(c)
                    End If
                Next

                Dim tag As String = sb.ToString()

                If tag.Length > 0 AndAlso seen.Add(tag) Then
                    Call result.Add(tag)
                End If
            Next

            Return result
        End Function

        ''' <summary>Quote a value for the flat YAML front matter parser.</summary>
        Private Shared Function YamlQuoted(text As String) As String
            Return """" & text.Replace("\", "\\").Replace("""", "\""") & """"
        End Function

        ''' <summary>Turn "weekly-csv-report" into "Weekly Csv Report".</summary>
        Private Shared Function MakeTitle(name As String) As String
            Dim parts As String() = name.Split(New Char() {"-"c, "_"c, "."c}, StringSplitOptions.RemoveEmptyEntries)

            For i As Integer = 0 To parts.Length - 1
                Dim part As String = parts(i)

                If part.Length > 0 Then
                    parts(i) = Char.ToUpperInvariant(part(0)) & part.Substring(1)
                End If
            Next

            Return String.Join(" ", parts)
        End Function

        Private Shared Function ComposeSkillMarkdown(name As String,
                                                     description As String,
                                                     version As String,
                                                     author As String,
                                                     tags As List(Of String),
                                                     flow As String,
                                                     inputSpec As String,
                                                     outputSpec As String,
                                                     constraints As String) As String

            Dim sb As New StringBuilder()

            ' The front matter has to start on the very first line: the
            ' SkillManager reads the closing '---' only when line one is '---'.
            Call sb.AppendLine("---")
            Call sb.AppendLine("name: " & name)
            Call sb.AppendLine("description: " & YamlQuoted(description))
            Call sb.AppendLine("version: " & YamlQuoted(version))

            If author.Length > 0 Then
                Call sb.AppendLine("author: " & YamlQuoted(author))
            End If

            If tags.Count > 0 Then
                Call sb.AppendLine("tags: [" & String.Join(", ", tags) & "]")
            End If

            Call sb.AppendLine("---")
            Call sb.AppendLine()
            Call sb.AppendLine("# " & MakeTitle(name))
            Call sb.AppendLine()
            Call sb.AppendLine("## Execution Flow")
            Call sb.AppendLine()
            Call sb.AppendLine(flow)

            If inputSpec.Length > 0 Then
                Call sb.AppendLine()
                Call sb.AppendLine("## Input Specification")
                Call sb.AppendLine()
                Call sb.AppendLine(inputSpec)
            End If

            If outputSpec.Length > 0 Then
                Call sb.AppendLine()
                Call sb.AppendLine("## Output Specification")
                Call sb.AppendLine()
                Call sb.AppendLine(outputSpec)
            End If

            If constraints.Length > 0 Then
                Call sb.AppendLine()
                Call sb.AppendLine("## Constraints")
                Call sb.AppendLine()
                Call sb.AppendLine(constraints)
            End If

            Return sb.ToString()
        End Function

        ''' <summary>
        ''' Parse the optional files JSON and validate every path against the
        ''' skill folder. Returns Nothing with the reason set on any problem,
        ''' so the whole call fails instead of writing half a package.
        ''' </summary>
        Private Shared Function ParseFiles(files As String, skillFolder As String, ByRef reason As String) As List(Of SkillFile)
            reason = Nothing

            Dim result As New List(Of SkillFile)()

            If String.IsNullOrWhiteSpace(files) Then
                Return result
            End If

            Dim document As JsonDocument

            Try
                document = JsonDocument.Parse(files)
            Catch ex As Exception
                reason = $"'files' is not valid json: {ex.Message}"
                Return Nothing
            End Try

            Dim prefix As String = TrimPath(skillFolder) & Path.DirectorySeparatorChar
            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim total As Long = 0

            Using document
                If document.RootElement.ValueKind <> JsonValueKind.Array Then
                    reason = "'files' must be a json array of {""path"", ""content""} objects."
                    Return Nothing
                End If

                For Each item As JsonElement In document.RootElement.EnumerateArray()
                    If item.ValueKind <> JsonValueKind.Object Then
                        reason = "every entry of 'files' must be an object with 'path' and 'content'."
                        Return Nothing
                    End If

                    Dim pathNode As JsonElement
                    Dim contentNode As JsonElement

                    If Not item.TryGetProperty("path", pathNode) OrElse pathNode.ValueKind <> JsonValueKind.String Then
                        reason = "every entry of 'files' needs a string 'path'."
                        Return Nothing
                    End If

                    If Not item.TryGetProperty("content", contentNode) OrElse contentNode.ValueKind <> JsonValueKind.String Then
                        reason = $"the entry '{pathNode.GetString()}' needs a string 'content'."
                        Return Nothing
                    End If

                    Dim relative As String = NormalizeRelativePath(pathNode.GetString(), reason)

                    If relative Is Nothing Then
                        Return Nothing
                    End If

                    Dim fileName As String = Path.GetFileName(relative)

                    If String.Equals(relative, "SKILL.md", StringComparison.OrdinalIgnoreCase) OrElse
                       String.Equals(relative, "manifest.yaml", StringComparison.OrdinalIgnoreCase) Then

                        reason = $"'files' may not write '{relative}': the tool owns the skill manifest files."
                        Return Nothing
                    End If

                    If Not AllowedExtensions.Contains(Path.GetExtension(fileName)) Then
                        reason = $"'{relative}' is not a text file the tool accepts (allowed: {String.Join(", ", AllowedExtensions.OrderBy(Function(x) x))})."
                        Return Nothing
                    End If

                    If Not seen.Add(relative) Then
                        reason = $"'files' lists '{relative}' more than once."
                        Return Nothing
                    End If

                    Dim content As String = contentNode.GetString()
                    Dim size As Long = Encoding.UTF8.GetByteCount(If(content, ""))
                    total += size

                    If size > MaxFileBytes Then
                        reason = $"'{relative}' is {size} bytes, above the {MaxFileBytes} byte limit per file."
                        Return Nothing
                    End If

                    If total > MaxTotalBytes Then
                        reason = $"'files' payload is above the {MaxTotalBytes} byte limit in total."
                        Return Nothing
                    End If

                    Dim full As String

                    Try
                        full = Path.GetFullPath(Path.Combine(skillFolder, relative))
                    Catch ex As Exception
                        reason = $"'files' path '{relative}' cannot be resolved: {ex.Message}"
                        Return Nothing
                    End Try

                    If Not full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) Then
                        reason = $"'files' path '{relative}' escapes the skill folder and is rejected."
                        Return Nothing
                    End If

                    Call result.Add(New SkillFile With {.RelativePath = relative, .Content = If(content, "")})
                Next
            End Using

            Return result
        End Function

        ''' <summary>
        ''' Normalise a shipped file path to backslash form and reject
        ''' absolute, climbing or device-like paths.
        ''' </summary>
        Private Shared Function NormalizeRelativePath(raw As String, ByRef reason As String) As String
            Dim text As String = If(raw, "").Trim()

            If text.Length = 0 Then
                reason = "'files' contains an entry with an empty 'path'."
                Return Nothing
            End If

            If Path.IsPathRooted(text) OrElse text.IndexOf(":"c) >= 0 Then
                reason = $"'files' path '{text}' must be relative to the skill folder."
                Return Nothing
            End If

            Dim segments As String() = text.Split(New Char() {"\"c, "/"c}, StringSplitOptions.None)
            Dim kept As New List(Of String)()

            For Each segment As String In segments
                Dim part As String = segment.Trim()

                If part.Length = 0 OrElse part = "." OrElse part = ".." Then
                    reason = $"'files' path '{text}' may not be empty, '.' or '..' in any segment."
                    Return Nothing
                End If

                Call kept.Add(part)
            Next

            Return String.Join(Path.DirectorySeparatorChar.ToString(), kept)
        End Function

        ' ========================================================================
        ' write helpers
        ' ========================================================================

        Private Function NewBackupFolder(name As String) As String
            Return Path.Combine(_skillsRoot, ".backup", name & "-" & DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"))
        End Function

        ''' <summary>Remove the just written package and put the previous version back.</summary>
        Private Shared Sub Rollback(skillFolder As String, backup As String)
            Try
                If Directory.Exists(skillFolder) Then
                    Call Directory.Delete(skillFolder, True)
                End If
            Catch
            End Try

            If backup Is Nothing OrElse Not Directory.Exists(backup) Then
                Return
            End If

            Try
                Call Directory.Move(backup, skillFolder)
                Call PruneEmptyBackupRoot(backup)
            Catch
            End Try
        End Sub

        ''' <summary>
        ''' Delete the <c>.backup</c> holder once the last backup folder is
        ''' gone, so a successful replace leaves the skills root as it was.
        ''' </summary>
        Private Shared Sub PruneEmptyBackupRoot(backup As String)
            Dim parent As String = Path.GetDirectoryName(backup)

            If String.IsNullOrEmpty(parent) OrElse Not Directory.Exists(parent) Then
                Return
            End If

            Try
                If Directory.GetFileSystemEntries(parent).Length = 0 Then
                    Call Directory.Delete(parent)
                End If
            Catch
            End Try
        End Sub

        Private Shared Function TrimPath(raw As String) As String
            Dim full As String = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

            ' keep the trailing separator of a drive root such as "C:\"
            If full.Length <= 2 Then
                Return Path.GetFullPath(raw)
            End If

            Return full
        End Function

    End Class

End Namespace
