Imports Microsoft.VisualBasic.ComponentModel.Settings.Inf

Public Class LLMConfig

    Public Property provider As String
    Public Property key As String
    Public Property model As String

    ''' <summary>
    ''' 可选的「摘要模型」配置：用于生成会话标题与回合标题。
    ''' provider 与 model 都非空时才会生效，否则回退到 <see cref="provider"/> / <see cref="model"/>。
    ''' key 为空时同样回退到主配置的 key。
    ''' </summary>
    Public Property summary_provider As String
    Public Property summary_model As String
    Public Property summary_key As String

    Public Function CreateLLm() As LLMClient
        Return New LLMClient(LLMUrl.Create(provider, apikey:=key), model)
    End Function

    ''' <summary>独立摘要模型是否已配置完整（provider + model）。</summary>
    Public ReadOnly Property HasSummaryModel As Boolean
        Get
            Return Not String.IsNullOrWhiteSpace(summary_provider) AndAlso
                   Not String.IsNullOrWhiteSpace(summary_model)
        End Get
    End Property

    ''' <summary>
    ''' 摘要调用实际使用的 provider / model / key：优先 <c>[summary]</c> 段，
    ''' 缺失时逐项回退到主配置。
    ''' </summary>
    Public Function CreateSummaryLlm() As LLMClient
        Dim url As String = If(HasSummaryModel, summary_provider, provider)
        Dim name As String = If(HasSummaryModel, summary_model, model)
        Dim token As String = If(String.IsNullOrWhiteSpace(summary_key), key, summary_key)

        Return New LLMClient(LLMUrl.Create(url, apikey:=token), name)
    End Function

    Public Sub SaveDefault()
        Call Save(defaultConfig)
    End Sub

    Public Sub Save(ini As String)
        Using inifile As New IniFile(ini)
            Dim data = inifile.OpenSection("llm")

            Call data.SetValue("provider", provider)
            Call data.SetValue("key", key)
            Call data.SetValue("model", model)

            ' 摘要模型是可选的：即使为空也写回，用户才能在界面里把它清空
            Dim summary = inifile.OpenSection("summary")

            Call summary.SetValue("provider", summary_provider)
            Call summary.SetValue("model", summary_model)
            Call summary.SetValue("key", summary_key)
        End Using
    End Sub

    Public Shared Function Load(ini As String) As LLMConfig
        Dim inifile As New IniFile(ini)
        Dim config As Section = inifile.OpenSection("llm")
        Dim summary As Section = inifile.OpenSection("summary")
        Dim llm As New LLMConfig With {
            .key = config.GetValue("key"),
            .model = config.GetValue("model"),
            .provider = config.GetValue("provider"),
            .summary_provider = summary.GetValue("provider"),
            .summary_model = summary.GetValue("model"),
            .summary_key = summary.GetValue("key")
        }

        Return llm
    End Function

    Shared ReadOnly defaultConfig As String = App.ProductProgramData & "/llm.ini"

    Public Shared Function LoadDefault() As LLMConfig
        If Not defaultConfig.FileExists Then
            Call New LLMConfig().Save(defaultConfig)
        End If

        Return Load(defaultConfig)
    End Function

End Class
