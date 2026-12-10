Imports System.Collections.Generic
Imports System.Globalization
Imports System.Text
Imports System.Text.Json.Nodes
Imports Microsoft.VisualBasic.ApplicationServices.VM.JavaScript
Imports Microsoft.VisualBasic.ApplicationServices.VM.JavaScript.Runtime

''' <summary>
''' JavaScript 适配器：底层是 sciBASIC# 的 LiteJs 解释器。
''' 
''' 工具文档来自 JSDoc（<see cref="ScriptToolParser"/>）；执行时每次新建一个
''' 解释器，把参数按 JSDoc 顺序转成 JSON 数组，用展开语法调用目标函数。
''' </summary>
Friend Class JavaScriptLanguage
    Implements IScriptLanguage

    Private Const MaxResultChars As Integer = 200000

    Public ReadOnly Property Name As String Implements IScriptLanguage.Name
        Get
            Return ScriptLanguages.JavaScript
        End Get
    End Property

    Public ReadOnly Property Extension As String Implements IScriptLanguage.Extension
        Get
            Return ".js"
        End Get
    End Property

    Public Function Parse(source As String, filePath As String) As ScriptToolParseResult Implements IScriptLanguage.Parse
        Return ScriptToolParser.Parse(source, filePath)
    End Function

    Public Function CheckSyntax(source As String, filePath As String) As String Implements IScriptLanguage.CheckSyntax
        Try
            Call Parser.Parse(If(source, ""))

            Return Nothing
        Catch ex As Exception
            Return ex.Message
        End Try
    End Function

    Public Function Execute(tool As ScriptedTool,
                            arguments As IDictionary(Of String, String),
                            workspace As String) As String Implements IScriptLanguage.Execute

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

End Class
