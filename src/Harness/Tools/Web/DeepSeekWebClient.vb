Imports System.Net
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Text
Imports System.Text.Json

Namespace Tools.Web

    ''' <summary>
    ''' The http client of the two DeepSeek web tools, shared by
    ''' <see cref="SearchWebTool"/> and <see cref="WebFetchTool"/>.
    '''
    ''' It talks to the two server side tool endpoints of the DeepSeek api:
    ''' <c>POST {base}/v1/tools/search</c> for web search and
    ''' <c>POST {base}/v1/tools/fetch</c> for fetching one page as markdown.
    ''' Both are authenticated with a bearer token, exactly like the chat
    ''' completions endpoint.
    '''
    ''' Credential resolution: an explicit key wins, otherwise the
    ''' <see cref="EnvApiKey"/> environment variable is read; the base url
    ''' follows the same order against <see cref="EnvBaseUrl"/> and falls back
    ''' to <see cref="DefaultBaseUrl"/>. A missing key is reported by the
    ''' tools themselves, so this client can also be built without one.
    '''
    ''' Retry policy: only the statuses the documentation marks retryable -
    ''' 408 (request body read timeout), 429 (rate limit) and 5xx (server or
    ''' downstream failure) - are retried, at most
    ''' <see cref="MaxAttempts"/> attempts in total, waiting
    ''' <see cref="BackoffMilliseconds"/> between them. Every other 4xx is
    ''' reported at once: changing the request, not waiting, is what fixes
    ''' those. A transport level failure is retried the same way, because it
    ''' carries no server status at all.
    '''
    ''' A host or a test may hand in an <see cref="HttpMessageHandler"/> to
    ''' replace the transport; every other member goes through it unchanged.
    ''' </summary>
    Public Class DeepSeekWebClient

        ''' <summary>The default DeepSeek api base url.</summary>
        Public Const DefaultBaseUrl As String = "https://api.deepseek.com"

        ''' <summary>Environment variable that holds the DeepSeek api key.</summary>
        Public Const EnvApiKey As String = "DEEPSEEK_API_KEY"

        ''' <summary>Environment variable that overrides the api base url.</summary>
        Public Const EnvBaseUrl As String = "DEEPSEEK_BASE_URL"

        ''' <summary>Relative path of the search endpoint.</summary>
        Private Const SearchPath As String = "/v1/tools/search"

        ''' <summary>Relative path of the fetch endpoint.</summary>
        Private Const FetchPath As String = "/v1/tools/fetch"

        ''' <summary>Total attempts per request, the first one included.</summary>
        Private Const MaxAttempts As Integer = 3

        ''' <summary>Per attempt http timeout of the underlying client.</summary>
        Private Const HttpTimeoutSeconds As Integer = 60

        ''' <summary>Longest error text copied out of a response body.</summary>
        Private Const MaxErrorChars As Integer = 500

        Private ReadOnly _apiKey As String
        Private ReadOnly _baseUrl As String
        Private ReadOnly _http As HttpClient
        Private _backoff As Integer() = {1000, 2000}

        ''' <param name="apiKey">Explicit api key; the environment variable is read when it is empty.</param>
        ''' <param name="baseUrl">Explicit api base url; the environment variable, then the default, is used when it is empty.</param>
        ''' <param name="handler">Optional transport replacement, used by the offline self test.</param>
        Public Sub New(apiKey As String, baseUrl As String, Optional handler As HttpMessageHandler = Nothing)
            _apiKey = ResolveApiKey(apiKey)
            _baseUrl = ResolveBaseUrl(baseUrl)

            _http = If(handler Is Nothing, New HttpClient(), New HttpClient(handler))
            _http.Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds)
        End Sub

        ''' <summary>
        ''' The key the requests will be sent with, after the environment
        ''' fallback was applied. Nothing when no key is configured anywhere.
        ''' </summary>
        Public ReadOnly Property ApiKey As String
            Get
                Return _apiKey
            End Get
        End Property

        ''' <summary>The base url the requests will be sent to, without a trailing slash.</summary>
        Public ReadOnly Property BaseUrl As String
            Get
                Return _baseUrl
            End Get
        End Property

        ''' <summary>
        ''' Milliseconds to wait before the second and the third attempt.
        ''' Defaults to 1000 and 2000; a test shortens it to stay fast.
        ''' </summary>
        Public Property BackoffMilliseconds As Integer()
            Get
                Return _backoff
            End Get
            Set(value As Integer())
                If value Is Nothing OrElse value.Length = 0 Then
                    _backoff = {1000, 2000}
                Else
                    _backoff = value
                End If
            End Set
        End Property

        ''' <summary>
        ''' Resolve the api key: the explicit value first, then the
        ''' <see cref="EnvApiKey"/> environment variable. Nothing when neither
        ''' holds a non blank value.
        ''' </summary>
        Public Shared Function ResolveApiKey(Optional explicitKey As String = Nothing) As String
            If Not String.IsNullOrWhiteSpace(explicitKey) Then
                Return explicitKey.Trim()
            End If

            Dim fromEnv As String = Environment.GetEnvironmentVariable(EnvApiKey)

            If Not String.IsNullOrWhiteSpace(fromEnv) Then
                Return fromEnv.Trim()
            End If

            Return Nothing
        End Function

        ''' <summary>
        ''' Resolve the base url: the explicit value first, then the
        ''' <see cref="EnvBaseUrl"/> environment variable, then
        ''' <see cref="DefaultBaseUrl"/>. The result never ends with a slash.
        ''' </summary>
        Public Shared Function ResolveBaseUrl(Optional explicitUrl As String = Nothing) As String
            If Not String.IsNullOrWhiteSpace(explicitUrl) Then
                Return explicitUrl.Trim().TrimEnd("/"c)
            End If

            Dim fromEnv As String = Environment.GetEnvironmentVariable(EnvBaseUrl)

            If Not String.IsNullOrWhiteSpace(fromEnv) Then
                Return fromEnv.Trim().TrimEnd("/"c)
            End If

            Return DefaultBaseUrl
        End Function

        ''' <summary>
        ''' Run a web search and return the raw json response body.
        ''' </summary>
        ''' <param name="query">Search keywords, 1 to 128 characters.</param>
        ''' <param name="count">How many results to ask for, 1 to 50.</param>
        ''' <param name="oriQuestion">The original user question, or Nothing.</param>
        ''' <param name="localization">Region ip for localized results, or Nothing.</param>
        ''' <param name="needContent">True to also ask for the page content.</param>
        Public Function SearchAsync(query As String,
                                    count As Integer,
                                    oriQuestion As String,
                                    localization As String,
                                    needContent As Boolean) As Task(Of String)
            Dim ori As Object = Nothing

            If Not String.IsNullOrWhiteSpace(oriQuestion) Then
                ori = CObj(oriQuestion.Trim())
            End If

            Dim payload As New Dictionary(Of String, Object) From {
                {"query", query},
                {"count", count},
                {"ori_question", ori},
                {"localization", If(String.IsNullOrWhiteSpace(localization), "", localization.Trim())},
                {"need_content", needContent}
            }

            Return PostJsonAsync(SearchPath, JsonSerializer.Serialize(payload))
        End Function

        ''' <summary>
        ''' Fetch one web page and return the raw json response body, whose
        ''' <c>content</c> field holds the markdown text of the page.
        ''' </summary>
        ''' <param name="url">The http or https url of the page.</param>
        Public Function FetchAsync(url As String) As Task(Of String)
            Dim payload As New Dictionary(Of String, Object) From {
                {"url", url}
            }

            Return PostJsonAsync(FetchPath, JsonSerializer.Serialize(payload))
        End Function

        ''' <summary>
        ''' POST one json body to a tool endpoint, retrying the statuses the
        ''' documentation marks retryable, and return the response body of the
        ''' first successful attempt. A failure that survives the retries
        ''' raises <see cref="DeepSeekWebException"/>.
        ''' </summary>
        Private Async Function PostJsonAsync(path As String, json As String) As Task(Of String)
            Dim wait As Integer = 0

            For attempt As Integer = 1 To MaxAttempts
                If wait > 0 Then
                    Await Task.Delay(wait).ConfigureAwait(False)
                End If

                Try
                    Using request As New HttpRequestMessage(HttpMethod.Post, _baseUrl & path)
                        If Not String.IsNullOrEmpty(_apiKey) Then
                            request.Headers.Authorization = New AuthenticationHeaderValue("Bearer", _apiKey)
                        End If

                        request.Content = New StringContent(json, Encoding.UTF8, "application/json")

                        Using response As HttpResponseMessage = Await _http.SendAsync(request).ConfigureAwait(False)
                            Dim body As String = Await response.Content.ReadAsStringAsync().ConfigureAwait(False)

                            If response.IsSuccessStatusCode Then
                                Return body
                            End If

                            Dim status As Integer = CInt(response.StatusCode)

                            If IsRetryable(status) AndAlso attempt < MaxAttempts Then
                                wait = BackoffFor(attempt)
                                Continue For
                            End If

                            Throw New DeepSeekWebException(status, DescribeError(status, body))
                        End Using
                    End Using
                Catch ex As DeepSeekWebException
                    Throw
                Catch ex As HttpRequestException
                    ' no server status at all: a dead connection is worth a
                    ' retry, a broken one is reported once the attempts ran out
                    If attempt < MaxAttempts Then
                        wait = BackoffFor(attempt)
                    Else
                        Throw New DeepSeekWebException(0, $"network error: {ex.Message}")
                    End If
                End Try
            Next

            Throw New DeepSeekWebException(0, "the request never reached the api.")
        End Function

        ''' <summary>Statuses the documentation marks retryable.</summary>
        Private Shared Function IsRetryable(status As Integer) As Boolean
            Return status = CInt(HttpStatusCode.RequestTimeout) OrElse
                   status = CInt(HttpStatusCode.TooManyRequests) OrElse
                   status >= 500
        End Function

        ''' <summary>Backoff before the attempt after <paramref name="attempt"/>, clamped to the table.</summary>
        Private Function BackoffFor(attempt As Integer) As Integer
            Dim index As Integer = Math.Min(attempt, _backoff.Length) - 1

            Return Math.Max(0, _backoff(index))
        End Function

        ''' <summary>
        ''' Turn a failed response into one readable sentence: the message of
        ''' the OpenAI compatible error object when the body carries one,
        ''' otherwise a hint about what the status means.
        ''' </summary>
        Private Shared Function DescribeError(status As Integer, body As String) As String
            Dim message As String = Nothing

            If Not String.IsNullOrWhiteSpace(body) Then
                Try
                    Using doc As JsonDocument = JsonDocument.Parse(body)
                        Dim root As JsonElement = doc.RootElement
                        Dim err As JsonElement

                        If root.ValueKind = JsonValueKind.Object AndAlso
                           root.TryGetProperty("error", err) AndAlso
                           err.ValueKind = JsonValueKind.Object Then

                            Dim text As JsonElement

                            If err.TryGetProperty("message", text) AndAlso text.ValueKind = JsonValueKind.String Then
                                message = text.GetString()
                            End If
                        End If
                    End Using
                Catch
                    message = Nothing
                End Try
            End If

            If String.IsNullOrWhiteSpace(message) Then
                message = StatusHint(status)
            ElseIf message.Length > MaxErrorChars Then
                message = message.Substring(0, MaxErrorChars) & "..."
            End If

            Return message
        End Function

        ''' <summary>What a status without a readable error body usually means.</summary>
        Private Shared Function StatusHint(status As Integer) As String
            Select Case status
                Case CInt(HttpStatusCode.BadRequest)
                    Return "the request was rejected as invalid (bad header or body)"
                Case CInt(HttpStatusCode.Unauthorized)
                    Return "the api key is missing or invalid"
                Case CInt(HttpStatusCode.PaymentRequired)
                    Return "the account balance is insufficient, recharge before retrying"
                Case CInt(HttpStatusCode.Forbidden)
                    Return "the request was rejected by the security policy"
                Case CInt(HttpStatusCode.NotFound)
                    Return "no usable web page content was found for the url"
                Case CInt(HttpStatusCode.RequestTimeout)
                    Return "the request body could not be read in time"
                Case CInt(HttpStatusCode.RequestEntityTooLarge)
                    Return "the request body is too large"
                Case CInt(HttpStatusCode.TooManyRequests)
                    Return "the rate limit (qps) was exceeded, retry later"
                Case CInt(HttpStatusCode.GatewayTimeout)
                    Return "the downstream request timed out"
                Case Is >= 500
                    Return "the server had an internal error"
                Case Else
                    Return $"unexpected http status {status}"
            End Select
        End Function

    End Class

    ''' <summary>
    ''' Raised by <see cref="DeepSeekWebClient"/> when a request failed after
    ''' the retries ran out. <see cref="StatusCode"/> is 0 for a transport
    ''' level failure that never produced an http response.
    ''' </summary>
    Public Class DeepSeekWebException
        Inherits Exception

        ''' <summary>The http status of the failed response, or 0 for a network failure.</summary>
        Public ReadOnly Property StatusCode As Integer

        ''' <param name="statusCode">The http status, or 0 for a network failure.</param>
        ''' <param name="message">The readable reason, safe to hand back to the model.</param>
        Public Sub New(statusCode As Integer, message As String)
            MyBase.New(message)
            Me.StatusCode = statusCode
        End Sub

    End Class

End Namespace
