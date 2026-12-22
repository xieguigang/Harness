Public Enum SecurityPolicy

    ''' <summary>
    ''' read file only
    ''' </summary>
    [Readonly]
    ''' <summary>
    ''' ask user for permission for write file
    ''' </summary>
    AskPermission
    ''' <summary>
    ''' full control of the workspace files without asking; operations outside
    ''' the workspace still raise a permission request
    ''' </summary>
    FullControls
    ''' <summary>
    ''' full control of the workspace files plus unrestricted reads outside the
    ''' workspace; writes and execution outside the workspace raise a permission request
    ''' </summary>
    FullControlsReadOutside
    ''' <summary>
    ''' full control over the whole machine filesystem without asking anything
    ''' </summary>
    FullSystem

End Enum
