Imports System.Collections.Generic

''' <summary>
''' 执行一个脚本工具：按脚本语言（<c>.js</c> / <c>.lua</c>）分派到对应的适配器。
''' 
''' 每种语言的参数转换、返回值序列化与错误边界由各自的
''' <see cref="IScriptLanguage.Execute"/> 负责，这里只做分派。
''' </summary>
Public Module ScriptToolRuntime

    Public Function Execute(tool As ScriptedTool,
                            arguments As IDictionary(Of String, String),
                            workspace As String) As String

        If tool Is Nothing Then
            Return "error: the script tool is not defined"
        End If

        Dim language As IScriptLanguage = ScriptLanguages.ForTool(tool)

        If language Is Nothing Then
            Return $"error: no script language supports '{tool.FileName}'"
        End If

        Return language.Execute(tool, arguments, workspace)
    End Function

End Module
