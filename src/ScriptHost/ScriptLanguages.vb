Public Module ScriptLanguages

    Public Const JavaScript As String = "javascript"
    Public Const Lua As String = "lua"

    Private ReadOnly _javascript As New JavaScriptLanguage()
    Private ReadOnly _lua As New LuaLanguage()

    ''' <summary>已启用的脚本语言。</summary>
    Public Function All() As IScriptLanguage()
        Return New IScriptLanguage() {_javascript, _lua}
    End Function

    ''' <summary>按文件扩展名选择语言；未知扩展名按 JavaScript 处理。</summary>
    Public Function ForFile(filePath As String) As IScriptLanguage
        If IsLua(filePath) Then
            Return _lua
        End If

        Return _javascript
    End Function

    Public Function ForTool(tool As ScriptedTool) As IScriptLanguage
        If tool Is Nothing Then
            Return Nothing
        End If

        Return ForFile(tool.FilePath)
    End Function

    ''' <summary>把用户/界面传来的语言名规范化；空值默认为 JavaScript。</summary>
    Public Function Normalize(language As String) As String
        Dim value As String = If(language, "").Trim()

        If value.Equals(Lua, StringComparison.OrdinalIgnoreCase) OrElse value.Equals("lua", StringComparison.OrdinalIgnoreCase) Then
            Return Lua
        End If

        If value.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) Then
            Return Lua
        End If

        Return JavaScript
    End Function

    ''' <summary>语言对应的扩展名（含点）。</summary>
    Public Function ExtensionFor(language As String) As String
        Return If(Normalize(language) = Lua, ".lua", ".js")
    End Function

    ''' <summary>该文件是不是受支持的脚本（只接受 .js / .lua）。</summary>
    Public Function IsSupported(filePath As String) As Boolean
        Dim extension As String = System.IO.Path.GetExtension(If(filePath, ""))

        Return extension.Equals(".js", StringComparison.OrdinalIgnoreCase) OrElse
               extension.Equals(".lua", StringComparison.OrdinalIgnoreCase)
    End Function

    Private Function IsLua(filePath As String) As Boolean
        Return System.IO.Path.GetExtension(If(filePath, "")).Equals(".lua", StringComparison.OrdinalIgnoreCase)
    End Function

End Module
