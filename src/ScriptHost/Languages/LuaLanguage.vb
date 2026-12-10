Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Text.RegularExpressions
Imports Microsoft.VisualBasic.ApplicationServices.VM.Lua.Language
Imports Microsoft.VisualBasic.ApplicationServices.VM.Lua.Runtime
Imports Microsoft.VisualBasic.ApplicationServices.VM.Lua.Runtime.Interop

''' <summary>
''' Lua 适配器：底层是 sciBASIC# 的 Lua 5.4 解释器。
''' 
''' 工具文档来自 LuaLS 风格的注释（<c>---</c> 与 <c>---@param</c>）；
''' 执行时每次新建一个解释器，把参数按文档顺序转成 Lua 值调用全局函数。
''' </summary>
Friend Class LuaLanguage
    Implements IScriptLanguage

    Private Const MaxResultChars As Integer = 200000

    Private ReadOnly GlobalFunction As New Regex(
        "^\s*function\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled)

    Private ReadOnly AssignedFunction As New Regex(
        "^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*function\s*\(",
        RegexOptions.Compiled)

    ''' <summary>
    ''' <c>---@param name type 说明</c>（LuaLS），也接受
    ''' <c>---@param {type} name 说明</c>（JSDoc 风格）。
    ''' </summary>
    Private ReadOnly ParamTag As New Regex(
        "^@param\s+(?:\{(?<jsdoc>[^}]*)\}\s*)?(?<spec>[A-Za-z_][A-Za-z0-9_]*\??|\[[^\]]*\])(?:\s+(?<type>[^\s]+))?\s*(?<desc>.*)$",
        RegexOptions.Compiled)

    Private ReadOnly ValidName As New Regex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled)

    Public ReadOnly Property Name As String Implements IScriptLanguage.Name
        Get
            Return ScriptLanguages.Lua
        End Get
    End Property

    Public ReadOnly Property Extension As String Implements IScriptLanguage.Extension
        Get
            Return ".lua"
        End Get
    End Property

    ' ========================================================================
    ' 文档解析
    ' ========================================================================

    Public Function Parse(source As String, filePath As String) As ScriptToolParseResult Implements IScriptLanguage.Parse
        Dim result As New ScriptToolParseResult()
        Dim lines As String() = If(source, "").Replace(vbCrLf, vbLf).Split(ChrW(10))
        Dim index As Integer = 0
        Dim fileName As String = System.IO.Path.GetFileName(If(filePath, ""))

        While index < lines.Length
            If Not IsDocLine(lines(index)) Then
                index += 1
                Continue While
            End If

            Dim block As New List(Of String)

            While index < lines.Length AndAlso IsDocLine(lines(index))
                Call block.Add(StripDoc(lines(index)))
                index += 1
            End While

            ' 注释块与函数之间允许空行
            Dim probe As Integer = index

            While probe < lines.Length AndAlso lines(probe).Trim().Length = 0
                probe += 1
            End While

            If probe >= lines.Length Then
                Continue While
            End If

            Dim toolFunction As String = FunctionName(lines(probe))

            If toolFunction Is Nothing Then
                Continue While
            End If

            Dim doc As DocText = ReadDoc(block)

            If doc.Description.Length = 0 AndAlso doc.Parameters.Count = 0 Then
                Continue While
            End If

            If Not ValidName.IsMatch(toolFunction) Then
                Call result.Errors.Add(
                    $"{fileName}: 函数 '{toolFunction}' 不能作为工具名（只允许字母、数字、下划线，且不超过 64 个字符）")
                Continue While
            End If

            Dim previous As ScriptedTool = result.Tools.Find(
                Function(item As ScriptedTool) String.Equals(item.Name, toolFunction, StringComparison.Ordinal))

            If previous IsNot Nothing Then
                Call result.Tools.Remove(previous)
            End If

            Call result.Tools.Add(New ScriptedTool With {
                .Name = toolFunction,
                .Description = If(doc.Description.Length > 0, doc.Description, toolFunction),
                .FilePath = filePath,
                .Language = ScriptLanguages.Lua,
                .Parameters = doc.Parameters
            })
        End While

        Return result
    End Function

    Public Function CheckSyntax(source As String, filePath As String) As String Implements IScriptLanguage.CheckSyntax
        Try
            Call Parser.Parse(If(source, ""), "@" & System.IO.Path.GetFileName(If(filePath, "[string]")))

            Return Nothing
        Catch ex As Exception
            Return ex.Message
        End Try
    End Function

    Private Shared Function IsDocLine(line As String) As Boolean
        Dim text As String = If(line, "").TrimStart()

        Return text.StartsWith("---", StringComparison.Ordinal) AndAlso
               Not text.StartsWith("----", StringComparison.Ordinal)
    End Function

    Private Shared Function StripDoc(line As String) As String
        Dim text As String = If(line, "").TrimStart()

        If text.StartsWith("---", StringComparison.Ordinal) Then
            text = text.Substring(3)

            If text.StartsWith(" ", StringComparison.Ordinal) Then
                text = text.Substring(1)
            End If
        End If

        Return text.TrimEnd()
    End Function

    Private Function FunctionName(line As String) As String
        Dim text As String = If(line, "")

        Dim match As Match = GlobalFunction.Match(text)

        If match.Success Then
            Return match.Groups("name").Value
        End If

        match = AssignedFunction.Match(text)

        If match.Success Then
            Return match.Groups("name").Value
        End If

        Return Nothing
    End Function

    Private Class DocText
        Public Property Description As String = ""
        Public Property Parameters As New List(Of ScriptedToolParameter)()
    End Class

    Private Function ReadDoc(block As List(Of String)) As DocText
        Dim doc As New DocText()
        Dim description As New StringBuilder()
        Dim names As New HashSet(Of String)(StringComparer.Ordinal)
        Dim inTags As Boolean = False

        For Each raw As String In block
            Dim line As String = raw.Trim()

            If line.Length = 0 Then
                Continue For
            End If

            If line.StartsWith("@"c) Then
                inTags = True

                Dim parameter As Match = ParamTag.Match(line)

                If parameter.Success Then
                    Dim item As ScriptedToolParameter = ReadParameter(parameter)

                    If item IsNot Nothing AndAlso names.Add(item.Name) Then
                        Call doc.Parameters.Add(item)
                    End If
                End If

                Continue For
            End If

            If Not inTags Then
                If description.Length > 0 Then
                    Call description.Append(" "c)
                End If

                Call description.Append(line)
            End If
        Next

        doc.Description = description.ToString().Trim()

        Return doc
    End Function

    Private Function ReadParameter(match As Match) As ScriptedToolParameter
        Dim spec As String = match.Groups("spec").Value.Trim()
        Dim required As Boolean = True
        Dim defaultValue As String = Nothing

        If spec.StartsWith("[", StringComparison.Ordinal) AndAlso spec.EndsWith("]", StringComparison.Ordinal) Then
            required = False
            spec = spec.Substring(1, spec.Length - 2).Trim()

            Dim equals As Integer = spec.IndexOf("="c)

            If equals >= 0 Then
                defaultValue = spec.Substring(equals + 1).Trim().Trim(""""c)
                spec = spec.Substring(0, equals).Trim()
            End If
        End If

        If spec.EndsWith("?", StringComparison.Ordinal) Then
            required = False
            spec = spec.TrimEnd("?"c)
        End If

        If spec.Length = 0 Then
            Return Nothing
        End If

        Dim typeText As String = match.Groups("jsdoc").Value

        If String.IsNullOrWhiteSpace(typeText) Then
            typeText = match.Groups("type").Value
        End If

        If typeText.EndsWith("?", StringComparison.Ordinal) Then
            required = False
            typeText = typeText.TrimEnd("?"c)
        End If

        Return New ScriptedToolParameter With {
            .Name = spec,
            .Type = MapType(typeText),
            .Description = match.Groups("desc").Value.Trim().TrimStart("-"c).Trim(),
            .DefaultValue = defaultValue,
            .Required = required
        }
    End Function

    ''' <summary>Lua 类型注解 → JSON schema 类型（未知的一律按 string）。</summary>
    Private Function MapType(text As String) As String
        Dim value As String = If(text, "").Trim().ToLowerInvariant()

        Select Case value
            Case "integer", "int"
                Return "integer"
            Case "number", "float"
                Return "number"
            Case "boolean", "bool"
                Return "boolean"
            Case "table", "object", "map"
                Return "object"
            Case "array", "list"
                Return "array"
            Case Else
                Return "string"
        End Select
    End Function

    ' ========================================================================
    ' 执行
    ' ========================================================================

    Public Function Execute(tool As ScriptedTool,
                            arguments As IDictionary(Of String, String),
                            workspace As String) As String Implements IScriptLanguage.Execute

        Dim source As String

        Try
            source = System.IO.File.ReadAllText(tool.FilePath, System.Text.Encoding.UTF8)
        Catch ex As Exception
            Return $"error: 读取脚本 '{tool.FileName}' 失败：{ex.Message}"
        End Try

        Dim sink As New StringWriter()
        Dim interpreter As New Interpreter(New LuaIO(Nothing, sink, sink))
        interpreter.State.BaseDirectory = System.IO.Path.GetDirectoryName(tool.FilePath)

        Try
            ' 与 JavaScript 侧同名同义的宿主上下文
            Call interpreter.Register("harness", New With {
                .workspace = workspace,
                .tool = tool.Name,
                .file = tool.FilePath
            })

            ' 顶层 `function name(...)` 进入全局表
            Call interpreter.Evaluate(source, "@" & tool.FileName)

            Dim target As LuaValue = interpreter.GetGlobal(tool.Name)

            If target.Kind <> LuaValueKind.FunctionValue Then
                Return $"error: Lua 脚本里没有找到全局函数 '{tool.Name}'（local function 不能被宿主调用）"
            End If

            Dim values As LuaValue() = Evaluator.InvokeCallable(
                interpreter.State, target, BuildArguments(tool, arguments))

            Dim text As String = If(values IsNot Nothing AndAlso values.Length > 0, LuaText(values(0)), "")

            If text Is Nothing Then
                text = ""
            End If

            If text.Length > MaxResultChars Then
                text = text.Substring(0, MaxResultChars) &
                       vbCrLf & $"…（结果超过 {MaxResultChars} 字符，已截断）"
            End If

            Return text
        Catch ex As Exception
            Return "error: " & ex.Message
        End Try
    End Function

    ''' <summary>按文档的参数顺序把字符串参数转成 Lua 值；可选参数缺省为 nil。</summary>
    Private Function BuildArguments(tool As ScriptedTool,
                                    arguments As IDictionary(Of String, String)) As LuaValue()

        Dim values As New List(Of LuaValue)()

        For Each parameter As ScriptedToolParameter In tool.Parameters
            Dim raw As String = Nothing

            If arguments IsNot Nothing Then
                Call arguments.TryGetValue(parameter.Name, raw)
            End If

            If raw Is Nothing Then
                raw = parameter.DefaultValue
            End If

            If raw Is Nothing Then
                Call values.Add(LuaValue.Nil)
                Continue For
            End If

            Select Case parameter.Type
                Case "number"
                    Dim number As Double

                    If Double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, number) Then
                        Call values.Add(LuaValue.FromNumber(number))
                    Else
                        Call values.Add(LuaValue.FromString(raw))
                    End If

                Case "integer"
                    Dim whole As Long

                    If Long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, whole) Then
                        Call values.Add(LuaValue.FromInteger(whole))
                    Else
                        Call values.Add(LuaValue.FromString(raw))
                    End If

                Case "boolean"
                    Dim flag As Boolean

                    If Boolean.TryParse(raw, flag) Then
                        Call values.Add(LuaValue.FromBoolean(flag))
                    Else
                        Call values.Add(LuaValue.FromString(raw))
                    End If

                Case Else
                    Call values.Add(LuaValue.FromString(raw))
            End Select
        Next

        Return values.ToArray()
    End Function

    ''' <summary>脚本返回值 → 文本：字符串原样，表转 JSON，nil 为空串。</summary>
    Private Function LuaText(value As LuaValue) As String
        Select Case value.Kind
            Case LuaValueKind.Nil
                Return ""

            Case LuaValueKind.Str
                Return If(value.AsString Is Nothing, "", value.AsString.Text)

            Case LuaValueKind.TableValue
                Dim node As JsonNode = TableToNode(value.AsTable, New HashSet(Of LuaTable)())

                Return If(node Is Nothing, "null", node.ToJsonString())

            Case LuaValueKind.UserDataValue
                Dim proxy As LuaObject = TryCast(value.AsUserData, LuaObject)

                If proxy IsNot Nothing AndAlso proxy.Target IsNot Nothing Then
                    Return proxy.Target.ToString()
                End If

                Return value.ToString()

            Case Else
                Return value.ToString()
        End Select
    End Function

    ''' <summary>Lua 表 → JSON：1..n 连续整数键按数组输出，其余按键值对象输出。</summary>
    Private Function TableToNode(table As LuaTable, visited As HashSet(Of LuaTable)) As JsonNode
        If table Is Nothing Then
            Return Nothing
        End If

        If visited.Count >= 32 OrElse Not visited.Add(table) Then
            Return Nothing
        End If

        Try
            Dim length As Long = table.Length()
            Dim isArray As Boolean = length > 0

            If isArray Then
                For i As Long = 1 To length
                    If table.RawGet(LuaValue.FromInteger(i)).IsNil Then
                        isArray = False
                        Exit For
                    End If
                Next
            End If

            If isArray Then
                Dim array As New JsonArray()

                For i As Long = 1 To length
                    Call array.Add(ToNode(table.RawGet(LuaValue.FromInteger(i)), visited))
                Next

                Return array
            End If

            Dim obj As New JsonObject()

            For Each pair As KeyValuePair(Of LuaValue, LuaValue) In table.Pairs()
                Dim key As String = KeyText(pair.Key)

                If key Is Nothing Then
                    Continue For
                End If

                obj(key) = ToNode(pair.Value, visited)
            Next

            Return obj
        Finally
            Call visited.Remove(table)
        End Try
    End Function

    Private Function ToNode(value As LuaValue, visited As HashSet(Of LuaTable)) As JsonNode
        Select Case value.Kind
            Case LuaValueKind.Nil
                Return Nothing

            Case LuaValueKind.Str
                Return JsonValue.Create(value.AsString.Text)

            Case LuaValueKind.Bool
                Return JsonValue.Create(value.AsBoolean)

            Case LuaValueKind.Int
                Return JsonValue.Create(value.AsInteger)

            Case LuaValueKind.Float
                Return JsonValue.Create(value.AsDouble)

            Case LuaValueKind.TableValue
                Return TableToNode(value.AsTable, visited)

            Case Else
                Return JsonValue.Create(value.ToString())
        End Select
    End Function

    Private Function KeyText(key As LuaValue) As String
        If key.IsString Then
            Return key.AsString.Text
        End If

        If key.Kind = LuaValueKind.Int Then
            Return key.AsInteger.ToString(CultureInfo.InvariantCulture)
        End If

        If key.Kind = LuaValueKind.Float Then
            Return key.AsDouble.ToString(CultureInfo.InvariantCulture)
        End If

        Return Nothing
    End Function

End Class
