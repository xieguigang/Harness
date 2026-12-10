Imports System.Collections.Generic
Imports System.Text
Imports System.Text.RegularExpressions

''' <summary>
''' 从 JavaScript 源码里解析「带 JSDoc 的顶层函数」，把它们变成工具定义。
''' 
''' 只做静态文本分析，不执行脚本：工具列表在保存 / 载入时就能得到，
''' 不会因为脚本里的副作用而影响工作台。语法是否合法由
''' <see cref="ScriptToolLoader.CheckSyntax"/> 另行检查。
''' 
''' 识别规则：
''' <list>
'''   <item><c>/** ... */</c> 紧跟 <c>function name(...)</c> 或 <c>const name = (...) =&gt;</c> / <c>const name = function(...)</c>；</item>
'''   <item>注释正文（第一个 <c>@tag</c> 之前）是工具说明；</item>
'''   <item><c>@param {type} name 说明</c> 是参数；<c>[name]</c> / <c>[name=默认值]</c> 表示可选。</item>
''' </list>
''' </summary>
Public Module ScriptToolParser

    Private ReadOnly DocBlock As New Regex("/\*\*(?<body>[\s\S]*?)\*/", RegexOptions.Compiled)

    Private ReadOnly NamedFunction As New Regex(
        "^\s*(?:async\s+)?function\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*\(",
        RegexOptions.Compiled)

    Private ReadOnly AssignedFunction As New Regex(
        "^\s*(?:var|let|const)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*=\s*(?:async\s+)?(?:function\s*[A-Za-z0-9_$]*\s*\(|\()",
        RegexOptions.Compiled)

    Private ReadOnly ParamTag As New Regex(
        "^@param\s+(?:\{(?<type>[^}]*)\}\s*)?(?<spec>\[[^\]]*\]|[A-Za-z_$][A-Za-z0-9_$]*)\s*(?<desc>.*)$",
        RegexOptions.Compiled)

    ''' <summary>模型侧的功能名：字母或下划线开头，只含字母数字下划线。</summary>
    Private ReadOnly ValidName As New Regex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled)

    Private Class DocText
        Public Property Description As String = ""
        Public Property Parameters As New List(Of ScriptedToolParameter)()
    End Class

    ''' <summary>解析一个脚本文件的全部工具。</summary>
    ''' <param name="source">JavaScript 源码。</param>
    ''' <param name="filePath">脚本路径（写进 <see cref="ScriptedTool.FilePath"/>，也用于错误信息）。</param>
    Public Function Parse(source As String, filePath As String) As ScriptToolParseResult
        Dim result As New ScriptToolParseResult()
        Dim text As String = If(source, "")
        Dim fileName As String = System.IO.Path.GetFileName(If(filePath, ""))

        For Each block As Match In DocBlock.Matches(text)
            Dim functionName As String = FunctionAfter(text, block.Index + block.Length)

            If functionName Is Nothing Then
                Continue For
            End If

            Dim doc As DocText = ReadDoc(block.Groups("body").Value)

            If doc.Description.Length = 0 AndAlso doc.Parameters.Count = 0 Then
                Continue For
            End If

            If Not ValidName.IsMatch(functionName) Then
                Call result.Errors.Add(
                    $"{fileName}: 函数 '{functionName}' 不能作为工具名（只允许字母、数字、下划线，且不超过 64 个字符）")
                Continue For
            End If

            Dim previous As ScriptedTool = result.Tools.Find(
                Function(item As ScriptedTool) String.Equals(item.Name, functionName, StringComparison.Ordinal))

            If previous IsNot Nothing Then
                Call result.Tools.Remove(previous)
            End If

            Call result.Tools.Add(New ScriptedTool With {
                .Name = functionName,
                .Description = If(doc.Description.Length > 0, doc.Description, functionName),
                .Language = ScriptLanguages.JavaScript,
                .FilePath = filePath,
                .Parameters = doc.Parameters
            })
        Next

        Return result
    End Function

    ''' <summary>在注释块之后找函数名；遇到其它语句就返回 Nothing。</summary>
    Private Function FunctionAfter(source As String, offset As Integer) As String
        If offset >= source.Length Then
            Return Nothing
        End If

        Dim tail As String = source.Substring(offset).TrimStart()

        Dim named As Match = NamedFunction.Match(tail)

        If named.Success Then
            Return named.Groups("name").Value
        End If

        Dim assigned As Match = AssignedFunction.Match(tail)

        If assigned.Success Then
            Return assigned.Groups("name").Value
        End If

        Return Nothing
    End Function

    ''' <summary>把 JSDoc 正文拆成说明与参数表。</summary>
    Private Function ReadDoc(body As String) As DocText
        Dim doc As New DocText()
        Dim description As New StringBuilder()
        Dim names As New HashSet(Of String)(StringComparer.Ordinal)
        Dim inTags As Boolean = False

        For Each raw As String In body.Split(ChrW(10))
            Dim line As String = raw.Trim().TrimStart("*"c).Trim()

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

        If spec.Length = 0 Then
            Return Nothing
        End If

        Return New ScriptedToolParameter With {
            .Name = spec,
            .Type = MapType(match.Groups("type").Value),
            .Description = match.Groups("desc").Value.Trim().TrimStart("-"c).Trim(),
            .DefaultValue = defaultValue,
            .Required = required
        }
    End Function

    ''' <summary>JSDoc 类型 → JSON schema 类型（未知的一律按 string）。</summary>
    Private Function MapType(text As String) As String
        Dim value As String = If(text, "").Trim().ToLowerInvariant().Split("|"c)(0).Trim()

        Select Case value
            Case "int", "integer", "long", "int32", "int64", "short", "byte"
                Return "integer"
            Case "number", "float", "double", "decimal"
                Return "number"
            Case "boolean", "bool"
                Return "boolean"
            Case "object", "map", "dictionary", "json"
                Return "object"
            Case "array", "list", "string[]", "number[]", "int[]", "any[]"
                Return "array"
            Case Else
                Return "string"
        End Select
    End Function

End Module
