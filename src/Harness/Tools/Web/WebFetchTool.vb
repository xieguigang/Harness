Imports System.ComponentModel
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Threading.Tasks
Imports Microsoft.VisualBasic.CommandLine.Reflection

Namespace Tools.Web

    ''' <summary>
    ''' Tool "web_fetch": fetch one web page through the DeepSeek fetch api
    ''' and return its content converted to markdown.
    '''
    ''' The tool holds a reference to the <see cref="Sandbox"/> that owns it,
    ''' like every other tool, so the api credentials come from the sandbox
    ''' (<see cref="Sandbox.WebApiKey"/>, <see cref="Sandbox.WebApiBaseUrl"/>)
    ''' and fall back to the environment variables the shared
    ''' <see cref="DeepSeekWebClient"/> knows about.
    '''
    ''' A page that fits <see cref="MaxFetchChars"/> is returned inline, title
    ''' first. A larger page is truncated inline and its complete markdown is
    ''' saved into the workspace, under
    ''' <c>.harness/webfetch/fetch-yyyyMMdd-HHmmss.md</c> - the same artifact
    ''' pattern the grep tool uses for an oversized match list, so the save
    ''' goes through the security policy of the sandbox and is only reported,
    ''' never fatal, when it is refused.
    '''
    ''' The api key is never written to any log or artifact, and a failure -
    ''' a bad url, a missing key, a rate limited or errored request, a page
    ''' without readable content - comes back as an "Error: ..." string,
    ''' exactly like the other tools report their failures.
    ''' </summary>
    Public Class WebFetchTool

        ''' <summary>Longest url the api accepts.</summary>
        Private Const MaxUrlChars As Integer = 8192

        ''' <summary>Characters of markdown returned inline; a larger page is spilled to the workspace.</summary>
        Private Const MaxFetchChars As Integer = 50000

        ''' <summary>Characters of a response body quoted inside an error message.</summary>
        Private Const MaxBodyChars As Integer = 500

        Private ReadOnly _sandbox As Sandbox
        Private ReadOnly _client As Lazy(Of DeepSeekWebClient)

        ''' <param name="sandbox">The sandbox that holds the api credentials.</param>
        Public Sub New(sandbox As Sandbox)
            If sandbox Is Nothing Then
                Throw New ArgumentNullException(NameOf(sandbox))
            End If

            _sandbox = sandbox
            _client = New Lazy(Of DeepSeekWebClient)(
                Function() New DeepSeekWebClient(sandbox.WebApiKey, sandbox.WebApiBaseUrl))
        End Sub

        ''' <param name="sandbox">The sandbox that holds the api credentials.</param>
        ''' <param name="client">A prebuilt client, so a host or a test can supply its own transport.</param>
        Public Sub New(sandbox As Sandbox, client As DeepSeekWebClient)
            If sandbox Is Nothing Then
                Throw New ArgumentNullException(NameOf(sandbox))
            End If

            If client Is Nothing Then
                Throw New ArgumentNullException(NameOf(client))
            End If

            _sandbox = sandbox
            _client = New Lazy(Of DeepSeekWebClient)(Function() client)
        End Sub

        ''' <summary>
        ''' Fetch one web page and return its title and markdown content.
        ''' </summary>
        ''' <param name="url">The http or https url of the page. Must include a host, must not carry a username or password, and must be at most 8192 characters.</param>
        <Description("Fetch a web page with the DeepSeek fetch api and return its content converted to markdown, title first. The content is returned inline when the page fits; an oversized page is truncated inline and its complete markdown is saved into the workspace under .harness/webfetch/, with the path reported in the result.")>
        <ExportAPI("web_fetch")>
        Public Function web_fetch(
            <Argument("url", Description:="The http or https url of the page to fetch. Must include a host, must not carry a username or password, and must be at most 8192 characters.")> url As String
        ) As String
            If String.IsNullOrWhiteSpace(url) Then
                Return "Error: url is empty."
            End If

            Dim target As String = url.Trim()

            If target.Length > MaxUrlChars Then
                Return $"Error: url is longer than {MaxUrlChars} characters ({target.Length})."
            End If

            Dim uri As Uri = Nothing

            If Not Uri.TryCreate(target, UriKind.Absolute, uri) Then
                Return $"Error: invalid url: {target}"
            End If

            If uri.Scheme <> Uri.UriSchemeHttp AndAlso uri.Scheme <> Uri.UriSchemeHttps Then
                Return $"Error: only http and https urls are supported, got '{uri.Scheme}'."
            End If

            If String.IsNullOrEmpty(uri.Host) Then
                Return $"Error: the url has no host: {target}"
            End If

            If Not String.IsNullOrEmpty(uri.UserInfo) Then
                Return $"Error: the url must not carry a username or password: {target}"
            End If

            ' the key is read off the client, so the check reflects the key
            ' the request would actually carry: the sandbox credential, the
            ' environment variable, or a client the host injected directly
            If String.IsNullOrEmpty(_client.Value.ApiKey) Then
                Return $"Error: no DeepSeek api key is configured for 'web_fetch'. Set the environment variable {DeepSeekWebClient.EnvApiKey}, or assign Sandbox.WebApiKey before the tools are registered."
            End If

            Dim json As String

            Try
                json = Task.Run(Function() _client.Value.FetchAsync(target)).GetAwaiter().GetResult()
            Catch ex As DeepSeekWebException
                Return $"Error: fetch failed (http {ex.StatusCode}): {ex.Message}"
            Catch ex As Exception
                Return $"Error: fetch failed: {ex.Message}"
            End Try

            Return RenderPage(json, target)
        End Function

        ''' <summary>
        ''' Render the title and the markdown content of a fetch response,
        ''' spilling an oversized page into the workspace.
        ''' </summary>
        Private Function RenderPage(json As String, url As String) As String
            Dim doc As JsonDocument

            Try
                doc = JsonDocument.Parse(json)
            Catch ex As Exception
                Return $"Error: could not parse the fetch response: {Truncate(json, MaxBodyChars)}"
            End Try

            Using doc
                Dim root As JsonElement = doc.RootElement
                Dim title As String = Nothing
                Dim content As String = Nothing

                If root.ValueKind = JsonValueKind.Object Then
                    title = ReadString(root, "title")
                    content = ReadString(root, "content")
                End If

                If String.IsNullOrWhiteSpace(content) Then
                    Return $"Error: the fetch api returned no content for '{url}'. The page may be unavailable, blocked, or hold no readable text."
                End If

                Dim sb As New StringBuilder()
                sb.AppendLine($"title: {If(String.IsNullOrWhiteSpace(title), "(no title)", title)}")
                sb.AppendLine($"url: {url}")
                sb.AppendLine("content:")
                sb.AppendLine()

                If content.Length > MaxFetchChars Then
                    Dim note As String = SpillContent(content)

                    sb.AppendLine(content.Substring(0, MaxFetchChars))
                    sb.AppendLine()
                    sb.AppendLine($" ... [truncated, the page holds {content.Length} characters in total]")

                    If Not String.IsNullOrEmpty(note) Then
                        sb.AppendLine(note)
                    End If
                Else
                    sb.Append(content)
                End If

                Return sb.ToString().TrimEnd()
            End Using
        End Function

        ''' <summary>
        ''' Save the complete markdown of an oversized page into the workspace
        ''' and report where it went. The write goes through the security
        ''' policy of the sandbox, exactly like the overflow dump of the grep
        ''' tool: a refused or failed save is reported, never raised.
        ''' </summary>
        Private Function SpillContent(content As String) As String
            Dim target As String = _sandbox.ArtifactPath("webfetch", $"fetch-{DateTime.Now.ToString("yyyyMMdd-HHmmss")}.md")
            Dim denied As String = _sandbox.Authorize(SandboxOperation.Write, target, insideWorkspace:=True)

            If denied IsNot Nothing Then
                Return "(the complete page could not be saved under the current security policy.)"
            End If

            Try
                Call Directory.CreateDirectory(IO.Path.GetDirectoryName(target))
                Call File.WriteAllText(target, content, Encoding.UTF8)
            Catch ex As Exception
                Return $"(the complete page could not be saved: {ex.Message})"
            End Try

            Return $"(the complete page was saved to: {_sandbox.WorkspaceRelative(target)})"
        End Function

        ''' <summary>Read a string property, Nothing when it is absent or not a string.</summary>
        Private Shared Function ReadString(item As JsonElement, name As String) As String
            Dim value As JsonElement

            If item.ValueKind = JsonValueKind.Object AndAlso
               item.TryGetProperty(name, value) AndAlso
               value.ValueKind = JsonValueKind.String Then

                Return value.GetString()
            End If

            Return Nothing
        End Function

        ''' <summary>Keep the head of a text, for texts quoted inside an error message.</summary>
        Private Shared Function Truncate(text As String, limit As Integer) As String
            If String.IsNullOrEmpty(text) OrElse text.Length <= limit Then
                Return If(text, "")
            End If

            Return text.Substring(0, limit) & "..."
        End Function

    End Class

End Namespace
