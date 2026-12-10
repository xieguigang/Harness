Imports System.Collections.Generic

''' <summary>
''' 一个 JavaScript 工具函数的一个参数（来自 JSDoc 的 <c>@param</c>）。
''' </summary>
Public Class ScriptedToolParameter

    ''' <summary>参数名，必须与函数的形参名一致。</summary>
    Public Property Name As String

    ''' <summary>JSON schema 类型：string / number / integer / boolean / object / array。</summary>
    Public Property Type As String = "string"

    Public Property Description As String

    ''' <summary>JSDoc 里 <c>[name=default]</c> 的默认值；没有时为 Nothing。</summary>
    Public Property DefaultValue As String

    ''' <summary>没有方括号、也没有默认值时为必填。</summary>
    Public Property Required As Boolean = True

End Class

''' <summary>
''' 一个从 JavaScript 文件里解析出来的工具函数。
''' 
''' 名字就是脚本里的顶层函数名（同时也是模型看到的功能名）；
''' 说明与参数表全部来自函数上方的 JSDoc 注释。
''' </summary>
Public Class ScriptedTool

    Public Property Name As String
    Public Property Description As String

    ''' <summary>实现这个工具的脚本语言：<c>javascript</c> / <c>lua</c>。</summary>
    Public Property Language As String = ScriptLanguages.JavaScript

    ''' <summary>定义这个函数的脚本文件绝对路径。</summary>
    Public Property FilePath As String

    Public Property Parameters As New List(Of ScriptedToolParameter)()

    ''' <summary>脚本文件名（界面显示用）。</summary>
    Public ReadOnly Property FileName As String
        Get
            If String.IsNullOrEmpty(FilePath) Then
                Return ""
            End If

            Return System.IO.Path.GetFileName(FilePath)
        End Get
    End Property

End Class

''' <summary>解析一个脚本文件的结果：工具列表 + 文件级错误（函数名非法、JSDoc 不完整等）。</summary>
Public Class ScriptToolParseResult

    Public Property Tools As New List(Of ScriptedTool)()
    Public Property Errors As New List(Of String)()

End Class
