Imports System.Collections.Generic
Imports System.IO
Imports System.Text

''' <summary>
''' 脚本工具的目录约定、批量载入与语法检查。
''' 
''' 工具脚本固定放在工作区的 <c>.harness\tools\*.js</c>：
''' 与工作区绑定、随 <c>.harness</c> 一起被 gitignore，不会误提交。
''' </summary>
Public Module ScriptToolLoader

    ''' <summary>工作区内存放脚本工具的子目录名。</summary>
    Public Const FolderName As String = "tools"

    ''' <summary>某个工作区的脚本目录（不保证存在）。</summary>
    Public Function FolderOf(workspace As String) As String
        If String.IsNullOrWhiteSpace(workspace) Then
            Return ""
        End If

        Return System.IO.Path.Combine(workspace, ".harness", FolderName)
    End Function

    ''' <summary>
    ''' 载入目录下的 <c>.js</c> 与 <c>.lua</c>。解析失败的文件记入
    ''' <see cref="ScriptToolParseResult.Errors"/>，不会阻断其它脚本；
    ''' 同名工具保留第一个，后来的记一条错误。
    ''' </summary>
    Public Function LoadFolder(folder As String) As ScriptToolParseResult
        Dim result As New ScriptToolParseResult()

        If String.IsNullOrWhiteSpace(folder) OrElse Not System.IO.Directory.Exists(folder) Then
            Return result
        End If

        Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        For Each file As String In System.IO.Directory.EnumerateFiles(folder).
                                           Where(Function(path As String) ScriptLanguages.IsSupported(path)).
                                           OrderBy(Function(path As String) path, StringComparer.OrdinalIgnoreCase)

            Dim text As String

            Try
                text = System.IO.File.ReadAllText(file, System.Text.Encoding.UTF8)
            Catch ex As Exception
                Call result.Errors.Add($"{System.IO.Path.GetFileName(file)}: {ex.Message}")
                Continue For
            End Try

            Dim language As IScriptLanguage = ScriptLanguages.ForFile(file)

            ' 语法坏掉的脚本连工具都不注册，只留一条错误给界面提示
            Dim syntax As String = language.CheckSyntax(text, file)

            If syntax IsNot Nothing Then
                Call result.Errors.Add($"{System.IO.Path.GetFileName(file)}: 语法错误：{syntax}")
                Continue For
            End If

            Dim parsed As ScriptToolParseResult

            Try
                parsed = language.Parse(text, file)
            Catch ex As Exception
                Call result.Errors.Add($"{System.IO.Path.GetFileName(file)}: {ex.Message}")
                Continue For
            End Try

            Call result.Errors.AddRange(parsed.Errors)

            For Each tool As ScriptedTool In parsed.Tools
                If Not names.Add(tool.Name) Then
                    Call result.Errors.Add($"{System.IO.Path.GetFileName(file)}: 工具名 '{tool.Name}' 与其它脚本重复，已忽略")
                    Continue For
                End If

                Call result.Tools.Add(tool)
            Next
        Next

        Return result
    End Function

    ''' <summary>解析单个脚本源码（保存前的自检用）；按扩展名分派语言。</summary>
    Public Function Parse(source As String, filePath As String) As ScriptToolParseResult
        Return ScriptLanguages.ForFile(filePath).Parse(source, filePath)
    End Function

    ''' <summary>
    ''' 只检查语法；返回 Nothing 表示可以通过，否则是解释器给出的错误信息。
    ''' <paramref name="filePath"/> 只用来判断语言，省略时按 JavaScript 处理。
    ''' </summary>
    Public Function CheckSyntax(source As String, Optional filePath As String = "draft.js") As String
        Return ScriptLanguages.ForFile(filePath).CheckSyntax(source, filePath)
    End Function

End Module
