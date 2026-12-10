Imports System.Collections.Generic

''' <summary>
''' 一种脚本语言的完整实现：解析工具文档、语法检查、执行工具。
''' 
''' ScriptHost 只依赖这个接口，JavaScript 与 Lua 各自实现一份，
''' 因此新增语言不需要改工具注册、命令或界面。
''' </summary>
Public Interface IScriptLanguage

    ''' <summary>语言标识（<c>javascript</c> / <c>lua</c>），用于配置与命名。</summary>
    ReadOnly Property Name As String

    ''' <summary>脚本扩展名（<c>.js</c> / <c>.lua</c>）。</summary>
    ReadOnly Property Extension As String

    ''' <summary>从源码里解析工具定义（说明与参数来自该语言的文档注释）。</summary>
    Function Parse(source As String, filePath As String) As ScriptToolParseResult

    ''' <summary>只检查语法；返回 Nothing 表示通过。</summary>
    Function CheckSyntax(source As String, filePath As String) As String

    ''' <summary>执行一个工具，返回给模型的文本。</summary>
    Function Execute(tool As ScriptedTool,
                     arguments As IDictionary(Of String, String),
                     workspace As String) As String

End Interface
