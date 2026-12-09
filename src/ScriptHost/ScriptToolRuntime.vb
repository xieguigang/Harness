Imports System.Collections.Generic
Imports System.Globalization
Imports System.Text
Imports System.Text.Json.Nodes
Imports Microsoft.VisualBasic.ApplicationServices.VM.JavaScript
Imports Microsoft.VisualBasic.ApplicationServices.VM.JavaScript.Runtime

''' <summary>
''' 执行一个脚本工具。
''' 
''' 每次调用都用**全新的解释器**：脚本的顶层定义重新执行，全局状态不会在两次调用之间泄漏。
''' 参数按 JSDoc 的顺序组装成 JSON 数组，脚本侧用展开语法调用目标函数；
''' 返回值统一转成字符串（字符串原样，对象/数组转 JSON），异常变成 <c>error: ...</c>。
''' 
''' 脚本在宿主进程内运行，可用 <c>fs</c>/<c>path</c>/<c>Buffer</c> 与 CLR 反射桥接，
''' 权限与工作台进程相同；只需把 <c>.harness\tools</c> 里的脚本视为可信代码。
''' </summary>
Public Module ScriptToolRuntime

    ''' <summary>单次调用返回给模型的最大字符数，防止一次脚本输出撑爆上下文。</summary>
    Private Const MaxResultChars As Integer = 200000

    ''' <summary>
    ''' 执行工具并返回纯文本结果。
    ''' </summary>
    ''' <param name="tool">要调用的脚本函数。</param>
    ''' <param name="arguments">模型给出的参数（值都是字符串）。</param>
    ''' <param name="workspace">当前工作区绝对路径，注入为 <c>harness.workspace</c>。</param>
    Public Function Execute(tool As ScriptedTool,
                            arguments As IDictionary(Of String, String),
                            workspace As String) As String

        If tool Is Nothing Then
            Return "error: the script tool is not defined"
        End If

        Dim source As String

        Try
            source = System.IO.File.ReadAllText(tool.FilePath, System.Text.Encoding.UTF8)
        Catch ex As Exception
            Return $"error: 读取脚本 '{tool.FileName}' 失败：{ex.Message}"
        End Try

        Dim engine As New Interpreter(New LogTextIO()) With {
            .SourceFile = tool.FilePath
        }

        Dim savedBase As String = JsRuntime.ScriptBaseDirectory
        Dim savedFile As String = JsRuntime.CurrentScriptFile

        Try
            ' import 与 here() 都以脚本所在目录为基准
            JsRuntime.ScriptBaseDirectory = System.IO.Path.GetDirectoryName(tool.FilePath)
            JsRuntime.CurrentScriptFile = tool.FilePath

            Call engine.DefineGlobal("__harnessArgs", BuildArguments(tool, arguments))
            Call engine.DefineGlobal("harness", New With {
                .workspace = workspace,
                .tool = tool.Name,
                .file = tool.FilePath
            })

            ' 先执行脚本：顶层函数声明进入全局作用域
            Call engine.Evaluate(Parser.Parse(source))

            Dim callSource As String =
                "(function () {" & vbLf &
                "    try {" & vbLf &
                "        var r = " & tool.Name & "(...JSON.parse(__harnessArgs));" & vbLf &
                "        if (r === undefined || r === null) { return ''; }" & vbLf &
                "        if (typeof r === 'string') { return r; }" & vbLf &
                "        return JSON.stringify(r);" & vbLf &
                "    } catch (e) {" & vbLf &
                "        return 'error: ' + ((e && e.message) ? e.message : String(e));" & vbLf &
                "    }" & vbLf &
                "})()"

            Dim value As Object = engine.Evaluate(Parser.Parse(callSource))
            Dim text As String = If(TypeOf value Is String, DirectCast(value, String), Convert.ToString(value))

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
        Finally
            JsRuntime.ScriptBaseDirectory = savedBase
            JsRuntime.CurrentScriptFile = savedFile
        End Try
    End Function

    ''' <summary>按 JSDoc 的参数顺序把字符串参数转成 JSON 数组。</summary>
    Private Function BuildArguments(tool As ScriptedTool,
                                    arguments As IDictionary(Of String, String)) As String

        Dim array As New JsonArray()

        For Each parameter As ScriptedToolParameter In tool.Parameters
            Dim raw As String = Nothing

            If arguments IsNot Nothing Then
                Call arguments.TryGetValue(parameter.Name, raw)
            End If

            If raw Is Nothing Then
                raw = parameter.DefaultValue
            End If

            Select Case parameter.Type
                Case "number"
                    Dim number As Double

                    If Double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, number) Then
                        Call array.Add(JsonValue.Create(number))
                    Else
                        Call array.Add(JsonValue.Create(If(raw, "")))
                    End If

                Case "integer"
                    Dim whole As Long

                    If Long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, whole) Then
                        Call array.Add(JsonValue.Create(whole))
                    Else
                        Call array.Add(JsonValue.Create(If(raw, "")))
                    End If

                Case "boolean"
                    Dim flag As Boolean

                    If Boolean.TryParse(raw, flag) Then
                        Call array.Add(JsonValue.Create(flag))
                    Else
                        Call array.Add(JsonValue.Create(If(raw, "")))
                    End If

                Case Else
                    Call array.Add(JsonValue.Create(If(raw, "")))
            End Select
        Next

        Return array.ToJsonString()
    End Function

End Module
