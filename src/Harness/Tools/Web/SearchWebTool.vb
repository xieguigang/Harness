Imports System.ComponentModel
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Threading.Tasks
Imports Microsoft.VisualBasic.CommandLine.Reflection

Namespace Tools.Web

    ''' <summary>
    ''' Tool "search_web": search the web through the DeepSeek search api and
    ''' report the matching pages as text the model can read.
    '''
    ''' The tool holds a reference to the <see cref="Sandbox"/> that owns it,
    ''' like every other tool, so the api credentials come from the sandbox
    ''' (<see cref="Sandbox.WebApiKey"/>, <see cref="Sandbox.WebApiBaseUrl"/>)
    ''' and fall back to the environment variables the shared
    ''' <see cref="DeepSeekWebClient"/> knows about.
    '''
    ''' The report lists one block per result: its position, title, url, the
    ''' site name, the publish date, the authority and the rerank score, then
    ''' the long summary - the text meant for a model to read - and, when
    ''' need_content was asked for, the page content, truncated so that a
    ''' huge page cannot flood the conversation.
    '''
    ''' The api key is never written to any log or artifact, and a failure -
    ''' a bad query, a missing key, a rate limited or errored request - comes
    ''' back as an "Error: ..." string, exactly like the other tools report
    ''' their failures.
    ''' </summary>
    Public Class SearchWebTool

        ''' <summary>Results reported inline; the rest is only counted in the note.</summary>
        Private Const MaxResultsShown As Integer = 20

        ''' <summary>Characters of page content kept per result.</summary>
        Private Const MaxContentChars As Integer = 4000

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
        ''' Search the web and report the matching pages.
        ''' </summary>
        ''' <param name="query">Search keywords, 1 to 128 characters. Supports the operators site:domain.com, -site:domain.com, -word, -"phrase", "exact phrase", lang:zh,en, after:2025-01-01 and before:2025-01-01.</param>
        ''' <param name="count">How many results to ask for, 1 to 50. Defaults to 10; a value outside the range is clamped.</param>
        ''' <param name="ori_question">The original user question that triggered this search, used to improve relevance. Optional.</param>
        ''' <param name="localization">An ip address whose region should be preferred for localized results. Optional.</param>
        ''' <param name="need_content">Set to true to also return the text content of each result page, truncated. Defaults to false, which returns the summaries only.</param>
        <Description("Search the web with the DeepSeek search api. Returns one block per matching page: position, title, url, site name, publish date, authority, rerank score and the long summary, plus the page content (truncated) when need_content is true. Supports the search operators site:, -site:, -word, -""phrase"", ""exact phrase"", lang:, after: and before: inside query. count is clamped to 1 to 50 and defaults to 10.")>
        <ExportAPI("search_web")>
        Public Function search_web(
            <Argument("query", Description:="Search keywords, 1 to 128 characters. Supports the operators site:domain.com, -site:domain.com, -word, -""phrase"", ""exact phrase"", lang:zh,en, after:2025-01-01 and before:2025-01-01.")> query As String,
            <Argument("count", Description:="How many results to return, 1 to 50. Defaults to 10; a value outside the range is clamped.")> Optional count As Double = 10,
            <Argument("ori_question", Description:="The original user question that triggered this search, used to improve relevance. Optional.")> Optional ori_question As String = Nothing,
            <Argument("localization", Description:="An ip address whose region should be preferred for localized results. Optional.")> Optional localization As String = Nothing,
            <Argument("need_content", Description:="Set to true to also return the text content of each result page, truncated. Defaults to false, which returns the summaries only.")> Optional need_content As Boolean = False
        ) As String
            If String.IsNullOrWhiteSpace(query) Then
                Return "Error: query is empty."
            End If

            Dim text As String = query.Trim()

            If text.Length > 128 Then
                Return $"Error: query is longer than 128 characters ({text.Length})."
            End If

            Dim size As Integer = ClampCount(count)

            ' the key is read off the client, so the check reflects the key
            ' the request would actually carry: the sandbox credential, the
            ' environment variable, or a client the host injected directly
            If String.IsNullOrEmpty(_client.Value.ApiKey) Then
                Return $"Error: no DeepSeek api key is configured for 'search_web'. Set the environment variable {DeepSeekWebClient.EnvApiKey}, or assign Sandbox.WebApiKey before the tools are registered."
            End If

            Dim json As String

            Try
                json = Task.Run(Function() _client.Value.SearchAsync(text, size, ori_question, localization, need_content)).GetAwaiter().GetResult()
            Catch ex As DeepSeekWebException
                Return $"Error: search failed (http {ex.StatusCode}): {ex.Message}"
            Catch ex As Exception
                Return $"Error: search failed: {ex.Message}"
            End Try

            Return RenderResults(json, text, need_content)
        End Function

        ''' <summary>
        ''' Render the results array of a search response as the text report.
        ''' </summary>
        Private Function RenderResults(json As String, query As String, needContent As Boolean) As String
            Dim doc As JsonDocument

            Try
                doc = JsonDocument.Parse(json)
            Catch ex As Exception
                Return $"Error: could not parse the search response: {Truncate(json, MaxBodyChars)}"
            End Try

            Using doc
                Dim root As JsonElement = doc.RootElement
                Dim results As JsonElement

                If root.ValueKind <> JsonValueKind.Object OrElse
                   Not root.TryGetProperty("results", results) OrElse
                   results.ValueKind <> JsonValueKind.Array Then

                    Return $"Error: the search response has no results array: {Truncate(json, MaxBodyChars)}"
                End If

                Dim total As Integer = results.GetArrayLength()

                If total = 0 Then
                    Return $"No results found for ""{query}""."
                End If

                Dim sb As New StringBuilder()
                sb.AppendLine($"Found {total} results for ""{query}"":")
                sb.AppendLine()

                Dim shown As Integer = Math.Min(total, MaxResultsShown)

                For i As Integer = 0 To shown - 1
                    Call RenderResult(sb, results(i), i, needContent)
                Next

                If total > shown Then
                    sb.AppendLine($"(showing the first {shown} of {total} results; narrow the query to see a more relevant set.)")
                End If

                Return sb.ToString().TrimEnd()
            End Using
        End Function

        ''' <summary>Append the report block of one result.</summary>
        Private Shared Sub RenderResult(sb As StringBuilder, item As JsonElement, index As Integer, needContent As Boolean)
            Dim title As String = ReadString(item, "title")
            Dim url As String = ReadString(item, "url")

            sb.AppendLine($"[{index + 1}] {If(String.IsNullOrWhiteSpace(title), "(no title)", title)}")

            If Not String.IsNullOrWhiteSpace(url) Then
                sb.AppendLine($"    url: {url}")
            End If

            Dim meta As New List(Of String)()
            Dim siteName As String = ReadString(item, "site_name")

            If Not String.IsNullOrWhiteSpace(siteName) Then
                meta.Add($"site: {siteName}")
            End If

            Dim dateText As String = ReadString(item, "date")

            If Not String.IsNullOrWhiteSpace(dateText) Then
                meta.Add($"date: {dateText}")
            End If

            Dim authority As Integer = ReadInteger(item, "authority", -1)

            If authority >= 0 Then
                meta.Add($"authority: {authority}")
            End If

            Dim score As Double = ReadDouble(item, "rerank_score", 0.0)

            If score > 0.0 Then
                meta.Add($"score: {score}")
            End If

            If meta.Count > 0 Then
                sb.AppendLine($"    {String.Join(" | ", meta)}")
            End If

            ' the long summary is the text meant for a model to read; the
            ' snippet only fills in when the summary is missing
            Dim summary As String = ReadString(item, "summary")

            If String.IsNullOrWhiteSpace(summary) Then
                summary = ReadString(item, "snippet")
            End If

            If Not String.IsNullOrWhiteSpace(summary) Then
                sb.AppendLine($"    summary: {summary}")
            End If

            If needContent Then
                Dim content As String = ReadString(item, "content")

                If Not String.IsNullOrWhiteSpace(content) Then
                    sb.AppendLine($"    content: {TruncateWithNote(content, MaxContentChars)}")
                End If
            End If

            sb.AppendLine()
        End Sub

        ''' <summary>
        ''' The count the api accepts: 1 to 50. A malformed, fractional or out
        ''' of range value is clamped instead of rejected, because the api
        ''' documents the range and the model only needs to know the clamp.
        ''' </summary>
        Private Shared Function ClampCount(value As Double) As Integer
            If Double.IsNaN(value) OrElse Double.IsInfinity(value) OrElse value < 1.0 Then
                Return 1
            End If

            If value > 50.0 Then
                Return 50
            End If

            Return CInt(Math.Floor(value))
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

        ''' <summary>Read an integer property, <paramref name="fallback"/> when it is absent or not a number.</summary>
        Private Shared Function ReadInteger(item As JsonElement, name As String, fallback As Integer) As Integer
            Dim value As JsonElement

            If item.ValueKind = JsonValueKind.Object AndAlso
               item.TryGetProperty(name, value) AndAlso
               value.ValueKind = JsonValueKind.Number Then

                Dim number As Integer

                If value.TryGetInt32(number) Then
                    Return number
                End If
            End If

            Return fallback
        End Function

        ''' <summary>Read a number property, <paramref name="fallback"/> when it is absent or not a number.</summary>
        Private Shared Function ReadDouble(item As JsonElement, name As String, fallback As Double) As Double
            Dim value As JsonElement

            If item.ValueKind = JsonValueKind.Object AndAlso
               item.TryGetProperty(name, value) AndAlso
               value.ValueKind = JsonValueKind.Number Then

                Dim number As Double

                If value.TryGetDouble(number) Then
                    Return number
                End If
            End If

            Return fallback
        End Function

        ''' <summary>Keep the head of a text and say how much was dropped.</summary>
        Private Shared Function TruncateWithNote(text As String, limit As Integer) As String
            If String.IsNullOrEmpty(text) OrElse text.Length <= limit Then
                Return text
            End If

            Return text.Substring(0, limit) & $" ... [truncated, {text.Length - limit} more characters]"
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
