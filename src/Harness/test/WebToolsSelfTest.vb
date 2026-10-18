Imports System.IO
Imports System.Linq
Imports System.Net
Imports System.Net.Http
Imports System.Reflection
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks
Imports Harness
Imports Harness.Tools.Web
Imports Ollama
Imports Ollama.JSON.FunctionCall

Namespace HarnessSelfTest

    ''' <summary>
    ''' the offline verification of the two web tools. nothing here talks to
    ''' the real api: every call is driven through a stub
    ''' <see cref="HttpMessageHandler"/> that answers with scripted
    ''' responses, so the parameter validation, the report rendering, the
    ''' retry behaviour, the error mapping and the oversized page spill are
    ''' all exercised without a network.
    ''' </summary>
    Friend Module WebToolsSelfTest

        Private _passed As Integer
        Private _failed As Integer
        Private ReadOnly _failures As New List(Of String)
        Private _tempRoot As String

        ''' <summary>the test key handed to the stub backed clients.</summary>
        Private Const TestKey As String = "test-key"

        ''' <summary>characters of the oversized page of the spill test.</summary>
        Private Const SpillPageChars As Integer = 60000

        Friend Function RunAll() As Integer
            _tempRoot = Path.Combine(Path.GetTempPath(), "harness-webtools-selftest-" & Guid.NewGuid().ToString("N").Substring(0, 8))
            Directory.CreateDirectory(_tempRoot)

            Try
                RunTest("search renders the result report", AddressOf TestSearchRender)
                RunTest("search can include the page content", AddressOf TestSearchContent)
                RunTest("search clamps the count and validates the query", AddressOf TestSearchValidation)
                RunTest("search reports an empty result set", AddressOf TestSearchEmpty)
                RunTest("fetch returns the page markdown", AddressOf TestFetchRender)
                RunTest("fetch spills an oversized page to the workspace", AddressOf TestFetchSpill)
                RunTest("fetch validates the url", AddressOf TestFetchValidation)
                RunTest("a 429 response is retried", AddressOf TestRetryOn429)
                RunTest("a 401 response is reported", AddressOf TestError401)
                RunTest("a network failure is reported after the retries", AddressOf TestNetworkFailure)
                RunTest("a missing api key is reported", AddressOf TestMissingKey)
                RunTest("both tools are registered on the client", AddressOf TestRegisteredOnClient)
            Finally
                If Environment.GetEnvironmentVariable("HARNESS_KEEP_WEBTOOLS") <> "1" Then
                    Try
                        Directory.Delete(_tempRoot, True)
                    Catch
                    End Try
                End If
            End Try

            Console.WriteLine()
            Console.WriteLine($"[web tools self test] {_passed} passed, {_failed} failed.")

            If Environment.GetEnvironmentVariable("HARNESS_KEEP_WEBTOOLS") = "1" Then
                Console.WriteLine("the workspaces the test wrote are kept for review in " & _tempRoot)
            End If

            For Each failure In _failures
                Console.WriteLine("  FAILED: " & failure)
            Next

            Return If(_failed = 0, 0, 1)
        End Function

        Private Sub RunTest(name As String, body As Action)
            Console.WriteLine("== " & name)

            Try
                body()
            Catch ex As Exception
                Fail(name & ": unexpected " & ex.GetType().Name & ": " & ex.Message)
            End Try
        End Sub

        Private Sub Check(condition As Boolean, message As String)
            If condition Then
                _passed += 1
            Else
                Fail(message)
            End If
        End Sub

        Private Sub Fail(message As String)
            _failed += 1
            _failures.Add(message)
        End Sub

        ' ====================================================================
        ' helpers
        ' ====================================================================

        ''' <summary>
        ''' a sandbox rooted in its own folder of the test area, with the
        ''' write permission the oversized page spill needs.
        ''' </summary>
        Private Function NewSandbox(tag As String) As Sandbox
            Dim dir As String = Path.Combine(_tempRoot, tag)

            Directory.CreateDirectory(dir)

            Return New Sandbox(dir, SecurityPolicy.FullControls)
        End Function

        ''' <summary>
        ''' a search tool whose client talks to the stub handler, with the
        ''' retry backoff shortened so the retry tests stay fast.
        ''' </summary>
        Private Function NewSearchTool(sandbox As Sandbox, handler As StubHandler) As SearchWebTool
            Dim client As New DeepSeekWebClient(TestKey, "https://api.deepseek.com", handler)
            client.BackoffMilliseconds = {1, 2}

            Return New SearchWebTool(sandbox, client)
        End Function

        ''' <summary>
        ''' a fetch tool whose client talks to the stub handler, with the
        ''' retry backoff shortened.
        ''' </summary>
        Private Function NewFetchTool(sandbox As Sandbox, handler As StubHandler) As WebFetchTool
            Dim client As New DeepSeekWebClient(TestKey, "https://api.deepseek.com", handler)
            client.BackoffMilliseconds = {1, 2}

            Return New WebFetchTool(sandbox, client)
        End Function

        ''' <summary>
        ''' build the search response body of the api: <paramref name="count"/>
        ''' results, each with an optional page content of
        ''' <paramref name="contentChars"/> characters.
        ''' </summary>
        Private Function SearchBody(count As Integer, Optional contentChars As Integer = 0) As String
            Dim items As New List(Of Dictionary(Of String, Object))()

            For i As Integer = 1 To count
                items.Add(New Dictionary(Of String, Object) From {
                    {"rerank_score", 2.5 - i},
                    {"title", $"Result {i} title"},
                    {"url", $"https://example.com/page{i}"},
                    {"snippet", $"snippet {i}"},
                    {"summary", $"summary {i} with enough text"},
                    {"content", If(contentChars > 0, New String("c"c, contentChars), "")},
                    {"site_name", "Example News"},
                    {"site_icon", Nothing},
                    {"date", "2026-06-01T00:00:00+00:00"},
                    {"authority", 3}
                })
            Next

            Return JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"results", items}})
        End Function

        ''' <summary>build the fetch response body of the api.</summary>
        Private Function FetchBody(title As String, content As String) As String
            Return JsonSerializer.Serialize(New Dictionary(Of String, Object) From {
                {"title", title},
                {"content", content}
            })
        End Function

        ''' <summary>build the openai compatible error body of the api.</summary>
        Private Function ErrorBody(message As String) As String
            Return JsonSerializer.Serialize(New Dictionary(Of String, Object) From {
                {"error", New Dictionary(Of String, Object) From {
                    {"message", message},
                    {"type", "invalid_request_error"},
                    {"param", Nothing},
                    {"code", "invalid_request_error"}
                }}
            })
        End Function

        ''' <summary>
        ''' read one field out of a json request body, detached from the
        ''' parsed document so it survives its disposal.
        ''' </summary>
        Private Function BodyField(body As String, field As String) As JsonElement
            Using doc As JsonDocument = JsonDocument.Parse(body)
                Dim value As JsonElement

                If doc.RootElement.TryGetProperty(field, value) Then
                    Return value.Clone()
                End If
            End Using

            Return Nothing
        End Function

        ''' <summary>
        ''' invoke a registered tool through the private function registry of
        ''' the client, which is the very path an llm function call takes.
        ''' </summary>
        Private Function Drive(client As LLMClient, name As String, ParamArray args As String()) As String
            Dim field As FieldInfo = GetType(LLMClient).GetField("_caller", BindingFlags.Instance Or BindingFlags.NonPublic)

            If field Is Nothing Then
                Throw New InvalidOperationException("the llm client no longer holds a '_caller' field")
            End If

            Dim registry As Object = field.GetValue(client)
            Dim method As MethodInfo = registry.GetType().GetMethod("Call")
            Dim arguments As New Dictionary(Of String, String)(StringComparer.Ordinal)

            For i As Integer = 0 To args.Length - 1 Step 2
                arguments(args(i)) = args(i + 1)
            Next

            Dim invocation As New FunctionCall With {
                .name = name,
                .arguments = arguments
            }

            Return DirectCast(method.Invoke(registry, New Object() {invocation}), String)
        End Function

        ' ====================================================================
        ' the stub transport
        ' ====================================================================

        ''' <summary>one scripted answer of the stub transport.</summary>
        Private NotInheritable Class StubResponse

            Public ReadOnly Property Status As Integer
            Public ReadOnly Property Body As String

            Public Sub New(status As Integer, body As String)
                Me.Status = status
                Me.Body = body
            End Sub

        End Class

        ''' <summary>
        ''' a transport that hands out scripted responses in order and
        ''' records what it was asked, so a test can assert the request the
        ''' tool built and how often it was sent.
        ''' </summary>
        Private NotInheritable Class StubHandler
            Inherits HttpMessageHandler

            Private ReadOnly _responses As Queue(Of StubResponse)

            Public Calls As Integer
            Public LastPath As String
            Public LastBody As String
            Public LastAuthorization As String
            Public FailWith As Exception

            Public Sub New(ParamArray responses As StubResponse())
                _responses = New Queue(Of StubResponse)(responses)
            End Sub

            Protected Overrides Function SendAsync(request As HttpRequestMessage, cancellationToken As CancellationToken) As Task(Of HttpResponseMessage)
                Calls += 1
                LastPath = request.RequestUri.PathAndQuery
                LastAuthorization = If(request.Headers.Authorization Is Nothing, "", request.Headers.Authorization.ToString())
                LastBody = If(request.Content Is Nothing, "", request.Content.ReadAsStringAsync().Result)

                If FailWith IsNot Nothing Then
                    Return Task.FromException(Of HttpResponseMessage)(FailWith)
                End If

                If _responses.Count = 0 Then
                    Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.InternalServerError) With {
                        .Content = New StringContent(ErrorBody("the stub ran out of scripted responses"), Encoding.UTF8, "application/json")
                    })
                End If

                Dim scripted As StubResponse = _responses.Dequeue()

                Return Task.FromResult(New HttpResponseMessage(CType(scripted.Status, HttpStatusCode)) With {
                    .Content = New StringContent(scripted.Body, Encoding.UTF8, "application/json")
                })
            End Function

        End Class

        ' ====================================================================
        ' tests
        ' ====================================================================

        Private Sub TestSearchRender()
            Dim sandbox As Sandbox = NewSandbox("search-render")
            Dim handler As New StubHandler(New StubResponse(200, SearchBody(2)))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("deepseek v4")

            Check(report.Contains("Found 2 results"), "the report should count the results, got: " & report)
            Check(report.Contains("[1] Result 1 title"), "the report should list the first title, got: " & report)
            Check(report.Contains("url: https://example.com/page2"), "the report should list the url, got: " & report)
            Check(report.Contains("site: Example News"), "the report should list the site name, got: " & report)
            Check(report.Contains("date: 2026-06-01"), "the report should list the date, got: " & report)
            Check(report.Contains("authority: 3"), "the report should list the authority, got: " & report)
            Check(report.Contains("summary 2 with enough text"), "the report should list the summary, got: " & report)
            Check(Not report.Contains("content:"), "the report should not list content unless asked, got: " & report)
            Check(handler.LastPath = "/v1/tools/search", "the search endpoint should be called, got: " & handler.LastPath)
            Check(handler.LastAuthorization = "Bearer " & TestKey, "the bearer key should be sent, got: " & handler.LastAuthorization)
            Check(BodyField(handler.LastBody, "query").GetString() = "deepseek v4", "the query should be forwarded")
            Check(BodyField(handler.LastBody, "count").GetInt32() = 10, "the count should default to 10")
            Check(BodyField(handler.LastBody, "need_content").GetBoolean() = False, "need_content should default to false")
        End Sub

        Private Sub TestSearchContent()
            Dim sandbox As Sandbox = NewSandbox("search-content")
            Dim handler As New StubHandler(New StubResponse(200, SearchBody(1, contentChars:=9000)))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("deepseek v4", need_content:=True)

            Check(report.Contains("content:"), "the report should list the content when asked, got: " & report)
            Check(report.Contains("[truncated, 5000 more characters]"), "the content should be truncated with a note, got: " & report)
            Check(BodyField(handler.LastBody, "need_content").GetBoolean() = True, "need_content should be forwarded")
        End Sub

        Private Sub TestSearchValidation()
            Dim sandbox As Sandbox = NewSandbox("search-validation")
            ' one response per call: the blank and the too long queries are
            ' refused before any request leaves the tool, the three clamped
            ' ones each run a search
            Dim handler As New StubHandler(
                New StubResponse(200, SearchBody(1)),
                New StubResponse(200, SearchBody(1)),
                New StubResponse(200, SearchBody(1)))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Check(tool.search_web("   ").StartsWith("Error: query is empty"), "a blank query should be refused")
            Check(tool.search_web(New String("q"c, 200)).Contains("longer than 128 characters"), "a too long query should be refused")
            Check(tool.search_web("deepseek", count:=0).Contains("Found 1 result"), "a count below the range should be clamped and the search run")
            Check(BodyField(handler.LastBody, "count").GetInt32() = 1, "the clamped count should reach the api, got: " & handler.LastBody)
            Check(tool.search_web("deepseek", count:=99).Contains("Found 1 result"), "a count above the range should be clamped and the search run")
            Check(BodyField(handler.LastBody, "count").GetInt32() = 50, "the clamped count should reach the api, got: " & handler.LastBody)
            Check(tool.search_web("deepseek", count:=3.7).Contains("Found 1 result"), "a fractional count should be floored and the search run")
            Check(BodyField(handler.LastBody, "count").GetInt32() = 3, "the floored count should reach the api, got: " & handler.LastBody)
        End Sub

        Private Sub TestSearchEmpty()
            Dim sandbox As Sandbox = NewSandbox("search-empty")
            Dim handler As New StubHandler(New StubResponse(200, "{""results"":[]}"))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("zzz-no-such-thing-zzz")

            Check(report.Contains("No results found"), "an empty result set should be reported, got: " & report)
        End Sub

        Private Sub TestFetchRender()
            Dim sandbox As Sandbox = NewSandbox("fetch-render")
            Dim handler As New StubHandler(New StubResponse(200, FetchBody("DeepSeek Docs", "# Title" & vbLf & vbLf & "Some body text.")))
            Dim tool As WebFetchTool = NewFetchTool(sandbox, handler)

            Dim report As String = tool.web_fetch("https://api-docs.deepseek.com/guides/search")

            Check(report.Contains("title: DeepSeek Docs"), "the report should list the title, got: " & report)
            Check(report.Contains("url: https://api-docs.deepseek.com/guides/search"), "the report should list the url, got: " & report)
            Check(report.Contains("# Title"), "the report should hold the markdown, got: " & report)
            Check(report.Contains("Some body text."), "the report should hold the markdown body, got: " & report)
            Check(handler.LastPath = "/v1/tools/fetch", "the fetch endpoint should be called, got: " & handler.LastPath)
            Check(BodyField(handler.LastBody, "url").GetString() = "https://api-docs.deepseek.com/guides/search", "the url should be forwarded")
        End Sub

        Private Sub TestFetchSpill()
            Dim sandbox As Sandbox = NewSandbox("fetch-spill")
            Dim handler As New StubHandler(New StubResponse(200, FetchBody("Big Page", New String("y"c, SpillPageChars))))
            Dim tool As WebFetchTool = NewFetchTool(sandbox, handler)

            Dim report As String = tool.web_fetch("https://example.com/big")

            Check(report.Contains($"[truncated, the page holds {SpillPageChars} characters in total]"), "the report should say how large the page is, got: " & report)
            Check(report.Contains(".harness"), "the report should point at the artifact folder, got: " & report)
            Check(report.Contains("webfetch"), "the report should point at the webfetch folder, got: " & report)

            Dim folder As String = Path.Combine(Path.Combine(sandbox.Workspace, ".harness"), "webfetch")

            Check(Directory.Exists(folder), "the webfetch artifact folder should exist")

            If Directory.Exists(folder) Then
                Dim spilled() As String = Directory.GetFiles(folder, "*.md")

                Check(spilled.Length = 1, "the complete page should be saved once, found " & spilled.Length & " files")

                If spilled.Length = 1 Then
                    Check(File.ReadAllText(spilled(0)).Length = SpillPageChars, "the saved page should hold the complete content")
                End If
            End If
        End Sub

        Private Sub TestFetchValidation()
            Dim sandbox As Sandbox = NewSandbox("fetch-validation")
            Dim handler As New StubHandler(New StubResponse(200, FetchBody("t", "c")))
            Dim tool As WebFetchTool = NewFetchTool(sandbox, handler)

            Check(tool.web_fetch("  ").StartsWith("Error: url is empty"), "a blank url should be refused")
            Check(tool.web_fetch("not a url").Contains("invalid url"), "a malformed url should be refused")
            Check(tool.web_fetch("ftp://example.com/page").Contains("only http and https"), "a non http scheme should be refused")
            Check(tool.web_fetch("https://user:secret@example.com/page").Contains("username or password"), "a url with credentials should be refused")
            Check(tool.web_fetch(New String("u"c, 9000)).Contains("longer than 8192"), "a too long url should be refused")
            Check(tool.web_fetch("https://example.com/ok").Contains("title: t"), "a valid url should be fetched")
        End Sub

        Private Sub TestRetryOn429()
            Dim sandbox As Sandbox = NewSandbox("retry-429")
            Dim handler As New StubHandler(
                New StubResponse(429, ErrorBody("rate limit exceeded")),
                New StubResponse(200, SearchBody(1)))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("deepseek")

            Check(report.Contains("Found 1 result"), "a retried search should succeed, got: " & report)
            Check(handler.Calls = 2, "the 429 should be retried once, got " & handler.Calls & " calls")
        End Sub

        Private Sub TestError401()
            Dim sandbox As Sandbox = NewSandbox("error-401")
            Dim handler As New StubHandler(New StubResponse(401, ErrorBody("invalid api key")))
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("deepseek")

            Check(report.StartsWith("Error: search failed (http 401)"), "the 401 should be reported with its status, got: " & report)
            Check(report.Contains("invalid api key"), "the api message should be reported, got: " & report)
            Check(handler.Calls = 1, "a 401 should not be retried, got " & handler.Calls & " calls")
        End Sub

        Private Sub TestNetworkFailure()
            Dim sandbox As Sandbox = NewSandbox("network-failure")
            Dim handler As New StubHandler()
            handler.FailWith = New HttpRequestException("connection refused")
            Dim tool As SearchWebTool = NewSearchTool(sandbox, handler)

            Dim report As String = tool.search_web("deepseek")

            Check(report.StartsWith("Error: search failed"), "a network failure should be reported, got: " & report)
            Check(report.Contains("network error: connection refused"), "the transport message should be reported, got: " & report)
            Check(handler.Calls = 3, "a network failure should be retried up to 3 attempts, got " & handler.Calls & " calls")
        End Sub

        Private Sub TestMissingKey()
            Dim saved As String = Environment.GetEnvironmentVariable(DeepSeekWebClient.EnvApiKey)
            Environment.SetEnvironmentVariable(DeepSeekWebClient.EnvApiKey, Nothing)

            Try
                Dim sandbox As Sandbox = NewSandbox("missing-key")

                ' the one argument constructor builds its client lazily, so
                ' the key check of the tool runs before any transport exists
                Dim searchTool As New SearchWebTool(sandbox)
                Dim fetchTool As New WebFetchTool(sandbox)

                Dim searchReport As String = searchTool.search_web("deepseek")
                Dim fetchReport As String = fetchTool.web_fetch("https://example.com/")

                Check(searchReport.StartsWith("Error: no DeepSeek api key"), "the missing key should be reported, got: " & searchReport)
                Check(searchReport.Contains(DeepSeekWebClient.EnvApiKey), "the report should name the environment variable, got: " & searchReport)
                Check(fetchReport.StartsWith("Error: no DeepSeek api key"), "the missing key should be reported, got: " & fetchReport)
            Finally
                Environment.SetEnvironmentVariable(DeepSeekWebClient.EnvApiKey, saved)
            End Try
        End Sub

        ''' <summary>
        ''' walk the two tools through the real registration path: a sandbox
        ''' registers them on a client, and the call then goes through the
        ''' very function registry an llm response would use. With no key
        ''' configured anywhere the dispatch chain has to come back with the
        ''' readable error, which proves the schema, the wrapper and the tool
        ''' are all wired together.
        ''' </summary>
        Private Sub TestRegisteredOnClient()
            Dim saved As String = Environment.GetEnvironmentVariable(DeepSeekWebClient.EnvApiKey)
            Environment.SetEnvironmentVariable(DeepSeekWebClient.EnvApiKey, Nothing)

            Try
                Dim sandbox As Sandbox = NewSandbox("registration")
                Dim client As New LLMClient(New OpenAIProvider("http://127.0.0.1:1/", "no-key"), "web-tools-test")

                Call sandbox.RegisterTo(client)

                Check(sandbox.ToolNames.Contains("search_web"), "search_web should be listed in ToolNames, got: " & String.Join(", ", sandbox.ToolNames))
                Check(sandbox.ToolNames.Contains("web_fetch"), "web_fetch should be listed in ToolNames, got: " & String.Join(", ", sandbox.ToolNames))

                Dim searchCount As Integer = client.tools.Where(Function(t) t.function IsNot Nothing AndAlso t.function.name = "search_web").Count()
                Dim fetchCount As Integer = client.tools.Where(Function(t) t.function IsNot Nothing AndAlso t.function.name = "web_fetch").Count()

                Check(searchCount = 1, "search_web should be registered exactly once, got " & searchCount)
                Check(fetchCount = 1, "web_fetch should be registered exactly once, got " & fetchCount)

                Dim searchMeta As FunctionModel = client.tools.First(Function(t) t.function IsNot Nothing AndAlso t.function.name = "search_web").function

                Check(Not String.IsNullOrWhiteSpace(searchMeta.description), "the schema should carry a description")
                Check(searchMeta.parameters.properties.ContainsKey("query"), "the schema should expose the query parameter")
                Check(searchMeta.parameters.properties.ContainsKey("count"), "the schema should expose the count parameter")
                Check(searchMeta.parameters.properties.ContainsKey("need_content"), "the schema should expose the need_content parameter")

                Dim searchReport As String = Drive(client, "search_web", "query", "deepseek")
                Dim fetchReport As String = Drive(client, "web_fetch", "url", "https://example.com/")

                Check(searchReport.StartsWith("Error: no DeepSeek api key"), "the registered search_web should report the missing key, got: " & searchReport)
                Check(fetchReport.StartsWith("Error: no DeepSeek api key"), "the registered web_fetch should report the missing key, got: " & fetchReport)
            Finally
                Environment.SetEnvironmentVariable(DeepSeekWebClient.EnvApiKey, saved)
            End Try
        End Sub

    End Module

End Namespace
