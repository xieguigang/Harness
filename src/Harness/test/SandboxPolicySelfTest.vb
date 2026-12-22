Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Text
Imports Harness
Imports Microsoft.VisualBasic.ApplicationServices.Debugging

Namespace HarnessSelfTest

    ''' <summary>
    ''' Offline verification of the five <see cref="SecurityPolicy"/> levels and
    ''' the trusted-root handling. Nothing here talks to a model or the network:
    ''' every sandbox gets a handler that records the prompt and denies it, so
    ''' "allowed silently", "prompted" and "refused without asking" are
    ''' distinguishable.
    ''' 
    ''' The matrix under test:
    ''' 
    ''' - Readonly: inside read allowed, everything else refused (no prompt);
    ''' - AskPermission: inside read allowed, everything else prompts;
    ''' - FullControls (level 1): inside allowed, outside prompts;
    ''' - FullControlsReadOutside (level 2): inside allowed + outside read
    '''   allowed silently, outside write/execute prompts;
    ''' - FullSystem (level 3): everything allowed silently;
    ''' - a trusted root (the global skill folder) counts as inside.
    ''' </summary>
    Friend Module SandboxPolicySelfTest

        Private _passed As Integer
        Private _failed As Integer
        Private _failures As New List(Of String)()

        Private Structure Outcome

            Public Allowed As Boolean
            Public Prompted As Boolean
            Public Suggested As String

        End Structure

        Friend Function RunAll() As Integer
            _passed = 0
            _failed = 0
            _failures = New List(Of String)()

            Call DebugAudit.Reset()

            Dim root As String = Path.Combine(Path.GetTempPath(), "harness-sandbox-selftest-" & Guid.NewGuid().ToString("N").Substring(0, 8))
            Dim workspace As String = Path.Combine(root, "workspace-a")
            Dim outsideDir As String = Path.Combine(root, "workspace-b")
            Dim trusted As String = Path.Combine(root, "skills")

            Call Directory.CreateDirectory(workspace)
            Call Directory.CreateDirectory(outsideDir)
            Call Directory.CreateDirectory(trusted)

            Dim inside As String = Path.Combine(workspace, "notes.txt")
            Dim outside As String = Path.Combine(outsideDir, "report.md")
            Dim trustedFile As String = Path.Combine(trusted, "scripts.ps1")

            Try
                TestMatrix(workspace, trusted, inside, outside, trustedFile)
                TestTrustedRoot(workspace, trusted, inside, trustedFile)
                TestSuggestedPolicy(workspace, inside, outside)
                TestEscalation(workspace, inside, outside)
            Finally
                Try
                    Directory.Delete(root, True)
                Catch
                End Try
            End Try

            Dim logFolder As String = Path.Combine(Microsoft.VisualBasic.App.ProductProgramData, "logs")
            Dim reportPath As String = Path.Combine(logFolder, $"sandbox-selftest-{DateTime.Now:yyyyMMdd-HHmmss}.json")

            Call DebugAudit.SaveReport(reportPath)

            Console.WriteLine()
            Console.WriteLine($"[sandbox policy self test] {_passed} passed, {_failed} failed.")
            Console.WriteLine($"  audit report: {reportPath}")

            For Each line As String In _failures
                Call Console.WriteLine("  FAIL: " & line)
            Next

            Return If(_failed = 0, 0, 1)
        End Function

        ' ====================================================================
        ' 1. the full matrix
        ' ====================================================================

        Private Sub TestMatrix(workspace As String, trusted As String, inside As String, outside As String, trustedFile As String)
            Dim policies As SecurityPolicy() = {
                SecurityPolicy.[Readonly],
                SecurityPolicy.AskPermission,
                SecurityPolicy.FullControls,
                SecurityPolicy.FullControlsReadOutside,
                SecurityPolicy.FullSystem
            }

            Dim operations As SandboxOperation() = {
                SandboxOperation.Read,
                SandboxOperation.Write,
                SandboxOperation.Execute
            }

            For Each policy As SecurityPolicy In policies
                For Each operation As SandboxOperation In operations
                    ' inside the workspace
                    Dim expectedInside As Outcome = Expected(policy, operation, True)
                    Call Verify($"{policy} / {operation} / inside", workspace, trusted, policy, operation, inside, True, expectedInside)

                    ' outside the workspace
                    Dim expectedOutside As Outcome = Expected(policy, operation, False)
                    Call Verify($"{policy} / {operation} / outside", workspace, trusted, policy, operation, outside, False, expectedOutside)

                    ' inside a trusted root: behaves exactly like inside
                    Call Verify($"{policy} / {operation} / trusted", workspace, trusted, policy, operation, trustedFile, False, expectedInside)
                Next
            Next
        End Sub

        ''' <summary>
        ''' The expected outcome for one (policy, operation, zone) cell. "Zone" is
        ''' inside / outside; the trusted zone reuses the inside expectation.
        ''' </summary>
        Private Function Expected(policy As SecurityPolicy, operation As SandboxOperation, inside As Boolean) As Outcome
            Select Case policy
                Case SecurityPolicy.FullSystem
                    Return New Outcome With {.Allowed = True, .Prompted = False}

                Case SecurityPolicy.FullControlsReadOutside
                    If inside OrElse operation = SandboxOperation.Read Then
                        Return New Outcome With {.Allowed = True, .Prompted = False}
                    End If

                    Return New Outcome With {.Allowed = False, .Prompted = True}

                Case SecurityPolicy.FullControls
                    If inside Then
                        Return New Outcome With {.Allowed = True, .Prompted = False}
                    End If

                    Return New Outcome With {.Allowed = False, .Prompted = True}

                Case SecurityPolicy.[Readonly]
                    If inside AndAlso operation = SandboxOperation.Read Then
                        Return New Outcome With {.Allowed = True, .Prompted = False}
                    End If

                    Return New Outcome With {.Allowed = False, .Prompted = False}

                Case Else ' AskPermission
                    If inside AndAlso operation = SandboxOperation.Read Then
                        Return New Outcome With {.Allowed = True, .Prompted = False}
                    End If

                    Return New Outcome With {.Allowed = False, .Prompted = True}
            End Select
        End Function

        Private Function Evaluate(workspace As String, trusted As String, policy As SecurityPolicy,
                                  operation As SandboxOperation, target As String, insideWorkspace As Boolean,
                                  ByRef suggested As String) As Outcome

            Dim box As New Sandbox(workspace, policy)

            If Not String.IsNullOrEmpty(trusted) Then
                Call box.AddTrustedRoot(trusted)
            End If

            Dim prompted As Boolean = False
            Dim captured As String = Nothing

            AddHandler box.RequestPermission, Sub(sender As Object, e As PermissionEventArg)
                                                  prompted = True
                                                  captured = e.SuggestedPolicy
                                                  e.PermissionGranted = False
                                              End Sub

            Dim denial As String = box.Authorize(operation, target, insideWorkspace)

            Call box.CloseToolLog()

            suggested = captured

            Return New Outcome With {
                .Allowed = denial Is Nothing,
                .Prompted = prompted,
                .Suggested = captured
            }
        End Function

        ' ====================================================================
        ' 2. trusted root
        ' ====================================================================

        Private Sub TestTrustedRoot(workspace As String, trusted As String, inside As String, trustedFile As String)
            Dim box As New Sandbox(workspace, SecurityPolicy.FullControls)
            Call box.AddTrustedRoot(trusted)

            Call Check("trusted root is recognised", box.IsInsideTrustedRoot(trustedFile), trustedFile)
            Call Check("workspace path is not a trusted root", Not box.IsInsideTrustedRoot(inside), inside)
            Call box.CloseToolLog()
        End Sub

        ' ====================================================================
        ' 3. SuggestedPolicy
        ' ====================================================================

        Private Sub TestSuggestedPolicy(workspace As String, inside As String, outside As String)
            Dim suggested As String = Nothing
            Dim result As Outcome

            result = Evaluate(workspace, "", SecurityPolicy.AskPermission, SandboxOperation.Write, inside, True, suggested)
            Call Check("inside write suggests FullControls", suggested = "FullControls", If(suggested, "(null)"))

            result = Evaluate(workspace, "", SecurityPolicy.AskPermission, SandboxOperation.Read, outside, False, suggested)
            Call Check("outside read suggests FullControlsReadOutside", suggested = "FullControlsReadOutside", If(suggested, "(null)"))

            result = Evaluate(workspace, "", SecurityPolicy.AskPermission, SandboxOperation.Write, outside, False, suggested)
            Call Check("outside write suggests FullSystem", suggested = "FullSystem", If(suggested, "(null)"))

            result = Evaluate(workspace, "", SecurityPolicy.FullControls, SandboxOperation.Execute, outside, False, suggested)
            Call Check("outside execute suggests FullSystem", suggested = "FullSystem", If(suggested, "(null)"))

            result = Evaluate(workspace, "", SecurityPolicy.FullControlsReadOutside, SandboxOperation.Write, outside, False, suggested)
            Call Check("level 2 outside write suggests FullSystem", suggested = "FullSystem", If(suggested, "(null)"))
        End Sub

        ' ====================================================================
        ' 4. escalation keeps suggesting a level
        ' ====================================================================

        Private Sub TestEscalation(workspace As String, inside As String, outside As String)
            Dim box As New Sandbox(workspace, SecurityPolicy.AskPermission)
            Dim captured As String = Nothing
            Dim prompted As Boolean = False

            AddHandler box.RequestPermission, Sub(sender As Object, e As PermissionEventArg)
                                                  prompted = True
                                                  captured = e.SuggestedPolicy
                                                  e.PermissionGranted = False
                                              End Sub

            Dim denial As String = box.AuthorizeEscalation(SandboxOperation.Write, outside, "danger-full-access", "update the report")

            Call Check("escalation prompts", prompted AndAlso denial IsNot Nothing, If(denial, ""))
            Call Check("outside escalation suggests FullSystem", captured = "FullSystem", If(captured, "(null)"))

            captured = Nothing
            denial = box.AuthorizeEscalation(SandboxOperation.Write, inside, "workspace-write", "edit notes")

            Call Check("inside escalation suggests FullControls", captured = "FullControls", If(captured, "(null)"))

            Call box.CloseToolLog()
        End Sub

        ' ====================================================================
        ' assertions
        ' ====================================================================

        Private Sub Verify(label As String, workspace As String, trusted As String, policy As SecurityPolicy,
                           operation As SandboxOperation, target As String, insideWorkspace As Boolean,
                           expected As Outcome)
            Dim suggested As String = Nothing
            Dim result As Outcome = Evaluate(workspace, trusted, policy, operation, target, insideWorkspace, suggested)

            Call Check($"{label}: allowed={expected.Allowed} prompted={expected.Prompted}",
                       result.Allowed = expected.Allowed AndAlso result.Prompted = expected.Prompted,
                       $"allowed={result.Allowed} prompted={result.Prompted}")
        End Sub

        Private Sub Check(name As String, condition As Boolean, detail As String)
            Dim ok As Boolean = DebugAudit.Test(condition, name)

            If ok Then
                _passed += 1
            Else
                _failed += 1
                Call _failures.Add(name & " — " & detail)
            End If

            Call Console.WriteLine($"- [{(If(ok, "PASS", "FAIL"))}] {name} — {detail}")
        End Sub

    End Module

End Namespace
