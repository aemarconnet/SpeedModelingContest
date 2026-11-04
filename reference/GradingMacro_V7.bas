' ===========================================================
' SOLIDWORKS BATCH GRADING MACRO - v7
' ===========================================================
' IMPORT: remove older grading modules first (right-click >
' Remove > No), then File > Import File. Run Sub GradeMain.
' Strict ASCII only - no smart dashes or superscripts.
'
' ---- WHAT THIS DOES -------------------------------------
' Batch-opens every .SLDPRT under a student submissions tree,
' compares each one against a folder of faculty key parts, and
' writes a formatted Excel report: per-file verdicts, sketch
' quality, academic-integrity flags, a per-student summary, a
' per-sketch detail sheet, and optional side-by-side comparison
' sheets with isometric images and a 3D difference overlay.
' Student files are opened READ-ONLY and are never modified.
'
' ---- REPORT MODES (prompted, or set SW_GRADE_MODE=1/2/3) -
'  1  Data only        Results, Summary and Sketch Detail sheets
'  2  Photo sheets     + per-student sheets with key and student
'                        isometric images
'  3  Photo + overlay  + each submission is moved onto its key
'                        using mass properties, split into COMMON /
'                        MISSING / EXTRA bodies, and saved as a new
'                        part: Screenshots\OVERLAY_<file>.SLDPRT
'
' ---- v7 changes ------------------------------------------
'  * FIX: FIXED relations were never found. GetRelations takes a
'    FILTER (swSketchRelationFilterType_e, 0-7) but was handed the
'    relation TYPE swConstraintType_FIXED (17), which matches
'    nothing. All relations are now read and GetRelationType tested.
'  * FIX: sketches with fewer than two points were skipped, so a
'    lone Fixed point (a hole location, say) was never examined.
'  * FIX: sub-features are walked recursively, so sketches nested
'    more than one level deep are checked, and a sketch shared by
'    several features is reported once.
'  * Under-defined sketches are listed one line per sketch with
'    entity counts:  "Sketch2: 2 of 5 (1 line, 1 point)". Endpoints
'    and centers belong to their segment; only free-standing points
'    are counted on their own. Sortable count columns sit beside it.
'  * FIXED relations are listed per sketch with the entities fixed:
'    "Sketch1: 4 (Line1, Line2, Line3, Line4)".
'  * New "Sketch Detail" sheet: one filterable row per problem sketch.
'  * New mode 3, 3D overlay - see PHASE 3. Adds Shape Overlap,
'    Missing and Extra volume columns, and flags a part whose mass
'    matches the key but whose shape does not (and the reverse).
'  * One color code everywhere: faculty key GREEN, student ORANGE -
'    screenshots, sheet labels and the overlay part (common volume
'    see-through grey).
'  * Per-student sheet images are anchored to their own columns.
'    With default column widths the student image used to sit on
'    top of the property table.
'  * Submissions saved together as "First Last - file.SLDPRT" (one
'    folder per section) are split by student; a short section folder
'    like "-02" is added to the assignment name.
'  * Key matching ignores the student's own name in the file name, and
'    a part too far off to match by name or mass still gets graded:
'    against the only key, or (several keys) the nearest by radii of
'    gyration. Method column says "only key" / "by shape (loose)".
'  * SCALE flag: a part uniformly ~10x or ~25.4x the key (units slip).
'  * A part the user already has open in SolidWorks is read in place,
'    never recolored or closed; open errors are spelled out.
'
' ---- 3D overlay notes (mode 3) ---------------------------
'  * Only square turns (90 deg steps, plus 45 deg) are tried - never
'    best-fit angles, which tilted parts with mistakes a few degrees.
'  * Position is searched per axis (origin, center of mass, box ends)
'    and then finely, because an incomplete part's center of mass is
'    not where the key's is.
'  * Booleans that fail on exactly coincident faces (code 547) are
'    retried with the tool moved one micron; the slivers are dropped.
'  * The screenshot is taken before the hidden reference bodies are
'    added, so they can never cover the result.
'
' ---- carried over from v6 --------------------------------
'  * SaveBMP's return value is ignored; the file on disk is checked
'  * Screenshot color is set at body level with RealView off
'  * Two-phase run: folders enumerated first, then processed behind
'    a native SolidWorks progress bar
'  * Failure dialog copies an AI troubleshooting report to the
'    clipboard
'
' ---- VBA TRAPS THIS CODE DELIBERATELY AVOIDS -------------
'  * And/Or do NOT short-circuit; both operands always evaluate
'  * IIf is a function; both branches always evaluate
'  * "Enum" and friends are reserved and cannot be variable names
'  * Uncertain API members are called late-bound, because an
'    early-bound call to a missing member is a COMPILE error
'  * Under On Error Resume Next a failed "Set x = ..." leaves x
'    unchanged, so loop cursors are cleared before each advance
'  * Inside SolidWorks, Sqr and ^ intermittently raise Err 5 when the
'    argument is exactly 0 (which identical parts produce). Squares
'    are written as multiplications and roots go through SafeSqr.
' ===========================================================

Option Explicit

' ---------- Tolerances ----------
Const MATCH_TOL_PCT As Double = 0.5
Const CHECK_TOL_PCT As Double = 2#
Const OVL_OK_PCT As Double = 99.5      ' shape overlap at/above = accurate
Const OVL_CHECK_PCT As Double = 97#    ' shape overlap at/above = slight deviation
Const OVL_MAX_TRY As Long = 8          ' orientations boolean-tested per part
Const OVL_TENSOR_TOL As Double = 0.05  ' inertia-match slack when picking them
Const SHAPE_TOL As Double = 0.25       ' loose key match: radii of gyration within 25%
Const OVL_REFINE_BELOW As Double = 97# ' fine position search under this overlap %
Const OVL_REFINE_EVALS As Long = 36    ' ...at most this many booleans

' ---------- Appearance used for key parts (not saved) ----------
Const GREEN_P2M As String = "C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\data\graphics\materials\plastic\low gloss\green low gloss plastic.p2m"

' ---------- Constants ----------
Const swDocPART As Integer = 1
Const swOpenDocOptions_Silent As Long = &H1
Const swOpenDocOptions_ReadOnly As Long = &H2
Const KG_TO_G As Double = 1000#
Const M3_TO_MM3 As Double = 1000000000#
Const IMG_W As Long = 800
Const IMG_H As Long = 600
Const IMG_PTS As Double = 144          ' 2 inches tall
Const IMG_WIDE As Double = 192         ' 4:3 at 2 inches tall
Const IMG_COLW As Double = 37          ' Excel column width that holds one image
Const MAXR As Long = 5000
Const MAXK As Long = 500
Const MAXSD As Long = 20000
Const PI_C As Double = 3.14159265358979

' ---------- SolidWorks enum values (literal: no swconst dependency) ----------
Const REL_FILTER_ALL As Long = 0       ' swSketchRelationFilterType_e.swAll
Const REL_FIXED As Long = 17           ' swConstraintType_e.swConstraintType_FIXED
Const ST_UNDER As Long = 2             ' swConstrainedStatus_e
Const ST_FULL As Long = 3
Const ST_OVER As Long = 4
Const ST_NOSOLUTION As Long = 5
Const ST_INVALID As Long = 6
Const SOLID_BODY As Long = 0           ' swBodyType_e.swSolidBody
Const BOOL_INTERSECT As Long = 15901   ' swBodyOperationType_e
Const BOOL_CUT As Long = 15902
Const BOOL_ADD As Long = 15903
Const BOOLERR_DISJOINT As Long = 5     ' swBodyOperationError_e
Const BOOLERR_EMPTY As Long = 6
Const BOOLERR_NOINTERSECT As Long = 1067
Const TEMPLATE_PART As Long = 8        ' swUserPreferenceStringValue_e.swDefaultTemplatePart
Const SAVE_SILENT As Long = 1          ' swSaveAsOptions_e.swSaveAsOptions_Silent
Const ALL_CONFIGS As Long = 2          ' swInConfigurationOpts_e.swAllConfiguration
Const N_AXIS_ROT As Long = 24          ' square candidates come first
Const OVL_TRY_45 As Boolean = True     ' also try each square turn rotated 45 deg
Const ANC_ORIGIN As Long = 0           ' placement references, per axis
Const ANC_COM As Long = 1
Const ANC_LO As Long = 2
Const ANC_MID As Long = 3
Const ANC_HI As Long = 4
Const ANC_FIT As Long = 5              ' moved by the fine position search

' ---------- Colors ----------
Const CLR_KEY As Long = 5296274        ' key green    RGB(146,208,80)
Const CLR_OK As Long = 13561798        ' light green  RGB(198,239,206)
Const CLR_WARN As Long = 10284031      ' yellow       RGB(255,235,156)
Const CLR_BAD As Long = 13551615       ' red          RGB(255,199,206)
Const CLR_HDR As Long = 15849925       ' pale blue    RGB(197,217,241)
Const CLR_STU As Long = 3243501        ' orange       RGB(237,125,49)

' ---------- 3D colors: faculty green, student orange (0.0-1.0 RGB) ----------
Const KEY_R As Double = 0.13, KEY_G As Double = 0.72, KEY_B As Double = 0.2
Const STU_R As Double = 0.95, STU_G As Double = 0.5, STU_B As Double = 0.05

' One part's solid geometry as in-memory body copies. Mass properties
' use density 1, so they are purely geometric: material is ignored.
Private Type GeomInfo
    bodies As Collection
    vol As Double                  ' m3
    com(0 To 2) As Double          ' center of mass (m)
    cov(0 To 2, 0 To 2) As Double  ' second moment of volume about com
    sup As Object                  ' Reach() cache: direction -> extent
    note As String
End Type

' Everything ReadPart learns about one file.
Private Type PartInfo
    massG As Double
    volMM3 As Double
    mat As String
    createdBy As String
    underTxt As String
    nUSk As Long
    nUEnt As Long
    fixedTxt As String
    nFix As Long
    errMsg As String
    imgPath As String
    gyr(0 To 2) As Double          ' radii of gyration (mm), ascending
End Type

' ---------- Globals ----------
Dim swApp As SldWorks.SldWorks
Dim swMath As SldWorks.MathUtility
Dim objFSO As Object
Dim photoMode As Boolean
Dim overlayMode As Boolean
Dim gLastFile As String

' Enumerated paths (phase 1)
Dim keyPaths() As String
Dim nKeyPath As Long
Dim stuPaths() As String
Dim nStuPath As Long

' Progress
Dim swProg As SldWorks.UserProgressBar
Dim progOK As Boolean
Dim progDone As Long
Dim progTotal As Long

' Key table
Dim keyCount As Long
Dim kNorm() As String, kFile() As String, kPath() As String, kMat() As String, kImg() As String
Dim kNote() As String
Dim kMassG() As Double, kVolMM3() As Double, kGyr() As Double

' Student records
Dim nRec As Long
Dim rAsn() As String, rStu() As String, rFile() As String, rPath() As String
Dim rKeyIdx() As Long, rMethod() As String, rVerdict() As String
Dim rMassG() As Double, rVolMM3() As Double
Dim rMat() As String, rCreatedBy() As String, rFlags() As String
Dim rUnder() As String, rFixed() As String, rErr() As String, rImg() As String
Dim rUnderSk() As Long, rUnderEnt() As Long, rFixedN() As Long
Dim rIoU() As Double, rMissMM3() As Double, rExtraMM3() As Double, rGyr() As Double
Dim rAlign() As String, rOvlImg() As String
Dim rStamp() As Date

' Sketch Detail rows
Dim nSd As Long
Dim sdRec() As Long, sdSketch() As String, sdStatus() As String
Dim sdUnder() As Long, sdTotal() As Long, sdBreak() As String
Dim sdFixed() As Long, sdFixEnt() As String

' Sketch scan accumulators - reset for each part by ScanSketches
Dim scSeen As String, scRec As Long
Dim scUnderTxt As String, scNUSk As Long, scNUEnt As Long
Dim scFixedTxt As String, scNFix As Long
Dim scCreatedBy As String, scErr As String

' Boolean failure codes seen during the current overlay
Dim gBoolCodes As String

' ===========================================================
Sub GradeMain()
    Dim stage As String
    Dim errNum As Long
    Dim errDesc As String
    On Error GoTo EH

    stage = "init"
    Set swApp = Application.SldWorks
    Set objFSO = CreateObject("Scripting.FileSystemObject")

    Dim studentRoot As String, keyRoot As String
    studentRoot = Environ$("SW_GRADE_FOLDER")
    If studentRoot = "" Then studentRoot = BrowseForFolder("Select folder containing STUDENT submissions:")
    If studentRoot = "" Then Exit Sub
    keyRoot = Environ$("SW_GRADE_KEYS")
    If keyRoot = "" Then keyRoot = BrowseForFolder("Select FACULTY KEY folder (Cancel = no key matching):")

    If Not ChooseMode(keyRoot <> "") Then Exit Sub

    stage = "allocating"
    DimArrays

    ' ---------- PHASE 1: enumerate only, no SolidWorks activity ----------
    stage = "scanning folders"
    nKeyPath = 0: nStuPath = 0
    If keyRoot <> "" Then ListParts objFSO.GetFolder(keyRoot), keyPaths, nKeyPath, MAXK
    ListParts objFSO.GetFolder(studentRoot), stuPaths, nStuPath, MAXR

    If nStuPath = 0 Then
        MsgBox "No .SLDPRT files found under:" & vbCrLf & studentRoot, vbExclamation
        Exit Sub
    End If

    If MsgBox("Found " & nStuPath & " student part(s) and " & nKeyPath & " key part(s)." & vbCrLf & vbCrLf & _
              "Proceed?", vbOKCancel + vbInformation, "Ready to process") = vbCancel Then Exit Sub

    ' ---------- PHASE 2: process behind a progress bar ----------
    stage = "starting progress bar"
    progTotal = nKeyPath + nStuPath
    progDone = 0
    StartProgress "Grading submissions"

    swApp.CommandInProgress = True
    If Not photoMode Then swApp.DocumentVisible False, swDocPART

    stage = "reading key parts"
    keyCount = 0
    ProcessKeyList

    stage = "reading student parts"
    nRec = 0
    ProcessStudentList

    swApp.DocumentVisible True, swDocPART
    swApp.CommandInProgress = False
    EndProgress

    stage = "matching keys"
    MatchAllRecords

    stage = "cheat checks"
    RunCheatChecks

    ' ---------- PHASE 3: 3D overlays (mode 3) ----------
    If overlayMode Then
        stage = "building 3D overlays"
        RunOverlays
    End If

    stage = "building workbook"
    BuildWorkbook studentRoot

    MsgBox "Done." & vbCrLf & nRec & " student files, " & keyCount & " keys." & _
           IIf(overlayMode, vbCrLf & vbCrLf & "Overlay parts are in each submission's Screenshots folder (OVERLAY_*.SLDPRT).", ""), _
           vbInformation
    Exit Sub

EH:
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    EndProgress
    swApp.DocumentVisible True, swDocPART
    swApp.CommandInProgress = False
    ReportFailure stage, errNum, errDesc
End Sub

' Sets photoMode / overlayMode. Returns False on Cancel.
Private Function ChooseMode(ByVal haveKeys As Boolean) As Boolean
    ChooseMode = False
    Dim s As String
    s = Trim$(Environ$("SW_GRADE_MODE"))
    If s = "" Then
        s = InputBox("Choose the report mode:" & vbCrLf & vbCrLf & _
            "1 = Data only (fastest)" & vbCrLf & vbCrLf & _
            "2 = Photo sheets: key and student isometric images" & vbCrLf & vbCrLf & _
            "3 = Photo sheets + 3D overlay: each submission is squared up" & vbCrLf & _
            "     onto its key (90/45 degree turns, best-overlapping position)" & vbCrLf & _
            "     and a color-coded difference part is saved to its" & vbCrLf & _
            "     Screenshots folder (slowest)" & vbCrLf & vbCrLf & _
            "Student files are opened read-only and are never modified.", _
            "Grading report mode", "2")
        s = Trim$(s)
    End If

    Select Case s
        Case ""
            Exit Function                 ' Cancel
        Case "1"
            photoMode = False: overlayMode = False
        Case "2"
            photoMode = True: overlayMode = False
        Case "3"
            photoMode = True: overlayMode = True
        Case Else
            MsgBox "Unrecognized mode '" & s & "'. Enter 1, 2 or 3.", vbExclamation
            Exit Function
    End Select

    If overlayMode And Not haveKeys Then
        MsgBox "The 3D overlay needs a key folder to compare against." & vbCrLf & _
               "Continuing with photo sheets only.", vbInformation
        overlayMode = False
    End If
    ChooseMode = True
End Function

Private Sub DimArrays()
    ReDim keyPaths(1 To MAXK): ReDim stuPaths(1 To MAXR)
    ReDim kNorm(0 To MAXK): ReDim kFile(0 To MAXK): ReDim kPath(0 To MAXK): ReDim kMat(0 To MAXK)
    ReDim kImg(0 To MAXK): ReDim kNote(0 To MAXK)
    ReDim kMassG(0 To MAXK): ReDim kVolMM3(0 To MAXK): ReDim kGyr(0 To MAXK, 0 To 2)
    ReDim rAsn(1 To MAXR): ReDim rStu(1 To MAXR): ReDim rFile(1 To MAXR): ReDim rPath(1 To MAXR)
    ReDim rKeyIdx(1 To MAXR): ReDim rMethod(1 To MAXR): ReDim rVerdict(1 To MAXR)
    ReDim rMassG(1 To MAXR): ReDim rVolMM3(1 To MAXR)
    ReDim rMat(1 To MAXR): ReDim rCreatedBy(1 To MAXR): ReDim rFlags(1 To MAXR)
    ReDim rUnder(1 To MAXR): ReDim rFixed(1 To MAXR): ReDim rErr(1 To MAXR): ReDim rImg(1 To MAXR)
    ReDim rUnderSk(1 To MAXR): ReDim rUnderEnt(1 To MAXR): ReDim rFixedN(1 To MAXR)
    ReDim rIoU(1 To MAXR): ReDim rMissMM3(1 To MAXR): ReDim rExtraMM3(1 To MAXR)
    ReDim rGyr(1 To MAXR, 0 To 2)
    ReDim rAlign(1 To MAXR): ReDim rOvlImg(1 To MAXR)
    ReDim rStamp(1 To MAXR)
    nSd = 0
    ReDim sdRec(1 To MAXSD): ReDim sdSketch(1 To MAXSD): ReDim sdStatus(1 To MAXSD)
    ReDim sdUnder(1 To MAXSD): ReDim sdTotal(1 To MAXSD): ReDim sdBreak(1 To MAXSD)
    ReDim sdFixed(1 To MAXSD): ReDim sdFixEnt(1 To MAXSD)
End Sub

' ===========================================================
' PHASE 1 - pure filesystem enumeration (fast, no SW calls)
' Skips any Screenshots folder we previously created, which is
' also where overlay parts are saved.
' ===========================================================
Private Sub ListParts(ByVal folder As Object, ByRef arr() As String, ByRef n As Long, ByVal cap As Long)
    Dim f As Object, sf As Object
    For Each f In folder.Files
        If LCase(objFSO.GetExtensionName(f.Path)) = "sldprt" And n < cap Then
            n = n + 1
            arr(n) = f.Path
        End If
    Next f
    For Each sf In folder.SubFolders
        If LCase(sf.Name) <> "screenshots" Then ListParts sf, arr, n, cap
    Next sf
End Sub

' ===========================================================
' PROGRESS BAR (native SolidWorks - no cursor flicker)
' ===========================================================
Private Sub StartProgress(ByVal title As String)
    On Error Resume Next
    progOK = False
    swApp.GetUserProgressBar swProg
    If Not swProg Is Nothing Then
        swProg.Start 0, progTotal, title
        progOK = True
    End If
    On Error GoTo 0
End Sub

Private Sub StepProgress(ByVal caption As String)
    On Error Resume Next
    progDone = progDone + 1
    If progOK Then
        swProg.UpdateTitle caption & "  (" & progDone & " of " & progTotal & ")"
        swProg.UpdateProgress progDone
    End If
    On Error GoTo 0
End Sub

Private Sub EndProgress()
    On Error Resume Next
    If progOK Then swProg.End
    progOK = False
    Set swProg = Nothing
    On Error GoTo 0
End Sub

' ===========================================================
' PHASE 2 - key parts
' ===========================================================
Private Sub ProcessKeyList()
    Dim i As Long
    Dim info As PartInfo
    For i = 1 To nKeyPath
        gLastFile = keyPaths(i)
        StepProgress "Key: " & objFSO.GetFileName(keyPaths(i))
        If ReadPart(keyPaths(i), True, 0, info) Then
            kNorm(keyCount) = NormalizeName(objFSO.GetBaseName(keyPaths(i)))
            kFile(keyCount) = objFSO.GetFileName(keyPaths(i))
            kPath(keyCount) = keyPaths(i)
            kMassG(keyCount) = info.massG
            kVolMM3(keyCount) = info.volMM3
            kGyr(keyCount, 0) = info.gyr(0): kGyr(keyCount, 1) = info.gyr(1): kGyr(keyCount, 2) = info.gyr(2)
            kMat(keyCount) = info.mat
            kImg(keyCount) = info.imgPath
            kNote(keyCount) = info.errMsg
            keyCount = keyCount + 1
        End If
    Next i
End Sub

Private Sub ProcessStudentList()
    Dim i As Long
    Dim info As PartInfo
    For i = 1 To nStuPath
        gLastFile = stuPaths(i)
        StepProgress objFSO.GetFileName(stuPaths(i))
        nRec = nRec + 1
        Dim asn As String, stu As String
        ParseFromPath stuPaths(i), asn, stu
        rAsn(nRec) = asn
        rStu(nRec) = stu
        rFile(nRec) = objFSO.GetFileName(stuPaths(i))
        rPath(nRec) = stuPaths(i)
        rKeyIdx(nRec) = -1
        rIoU(nRec) = -1
        On Error Resume Next
        rStamp(nRec) = objFSO.GetFile(stuPaths(i)).DateLastModified
        On Error GoTo 0

        If ReadPart(stuPaths(i), False, nRec, info) Then
            rMassG(nRec) = info.massG: rVolMM3(nRec) = info.volMM3: rMat(nRec) = info.mat
            rGyr(nRec, 0) = info.gyr(0): rGyr(nRec, 1) = info.gyr(1): rGyr(nRec, 2) = info.gyr(2)
            rCreatedBy(nRec) = info.createdBy
            rUnder(nRec) = info.underTxt: rUnderSk(nRec) = info.nUSk: rUnderEnt(nRec) = info.nUEnt
            rFixed(nRec) = info.fixedTxt: rFixedN(nRec) = info.nFix
            rErr(nRec) = info.errMsg: rImg(nRec) = info.imgPath
            If Trim$(info.mat) = "" Then rFlags(nRec) = "NO MATERIAL; "
        Else
            rErr(nRec) = "OPEN FAILED: " & info.errMsg
        End If
    Next i
End Sub

' Walk UP the path to the "12345-67890 - Name - label" folder. Failing
' that, every submission sits in one folder as "First Last - file":
' the name comes from the file. Failing that, the parent folder.
Private Sub ParseFromPath(ByVal filePath As String, ByRef asn As String, ByRef stu As String)
    asn = "": stu = ""
    Dim parts() As String, i As Long, j As Long
    parts = Split(filePath, "\")
    For i = UBound(parts) - 1 To 1 Step -1
        Dim seg() As String
        seg = Split(parts(i), " - ")
        If UBound(seg) >= 2 And parts(i) Like "*#-#*" Then
            Dim s As String
            s = ""
            For j = 1 To UBound(seg) - 1
                If s <> "" Then s = s & " - "
                s = s & Trim$(seg(j))
            Next j
            stu = s
            If i >= 1 Then asn = CleanAssignment(parts(i - 1))
            Exit Sub
        End If
    Next i

    stu = NameFromFile(objFSO.GetBaseName(filePath))
    If stu <> "" Then
        ' a short folder like "-02" is a section: keep the quiz name with it
        If UBound(parts) >= 1 Then asn = CleanAssignment(parts(UBound(parts) - 1))
        If UBound(parts) >= 2 And Len(asn) <= 5 And asn Like "*#*" Then
            asn = CleanAssignment(parts(UBound(parts) - 2)) & " " & asn
        End If
        Exit Sub
    End If

    If UBound(parts) >= 1 Then stu = parts(UBound(parts) - 1)
    If UBound(parts) >= 2 Then asn = CleanAssignment(parts(UBound(parts) - 2))
End Sub

' "Jane Doe - QUIZ 2" -> "Jane Doe". Only when the text before
' the first " - " looks like a person: 2 to 4 words of letters.
Private Function NameFromFile(ByVal fileBase As String) As String
    NameFromFile = ""
    Dim p As Long, s As String, w() As String, j As Long, ch As String
    p = InStr(1, fileBase, " - ")
    If p < 2 Then Exit Function
    s = Trim$(Left$(fileBase, p - 1))
    w = Split(s, " ")
    If UBound(w) < 1 Or UBound(w) > 3 Then Exit Function
    For j = 1 To Len(s)
        ch = Mid$(s, j, 1)
        If Not (ch Like "[A-Za-z]" Or ch = " " Or ch = "'" Or ch = "-" Or ch = ".") Then Exit Function
    Next j
    NameFromFile = s
End Function

Private Function CleanAssignment(ByVal s As String) As String
    Dim p As Long
    p = InStr(1, s, " Download", vbTextCompare)
    If p > 1 Then CleanAssignment = Trim$(Left$(s, p - 1)) Else CleanAssignment = s
End Function

' ===========================================================
' OUTPUT TARGET - Screenshots folder beside the part.
' Creating a sibling folder never alters the part file itself.
' ===========================================================
Private Function ShotPath(ByVal partPath As String, ByVal prefix As String, ByVal ext As String) As String
    On Error GoTo Fail
    Dim shotDir As String
    shotDir = objFSO.GetParentFolderName(partPath) & "\Screenshots"
    If Not objFSO.FolderExists(shotDir) Then objFSO.CreateFolder shotDir
    ShotPath = shotDir & "\" & prefix & objFSO.GetBaseName(partPath) & ext
    Exit Function
Fail:
    ShotPath = ""
End Function

' ===========================================================
' SCREENSHOT COLORS (in memory only): faculty key GREEN,
' student submission ORANGE - the same pair the overlay uses.
' Two independent mechanisms, applied in order of reliability:
'   1. Flat color via material property values - supported on
'      every version, and cannot silently no-op.
'   2. Keys only: the glossy green .p2m if the file can be located.
' If step 2 fails, step 1 still leaves the part green.
' Neither is ever saved: the doc is read-only and CloseDoc
' discards the change.
' ===========================================================
Private Sub ApplyPartColor(ByVal m As SldWorks.ModelDoc2, ByVal pd As SldWorks.PartDoc, _
    ByVal isKey As Boolean, ByRef errMsg As String)
    On Error Resume Next
    Const swAllConfiguration_c As Long = 2
    Const swSolidBody_c As Long = 0
    Const swThisDisplayState_c As Long = 1
    Const swEnableRealViewGraphics_c As Long = 75

    ' Color as material property values. Entries 0-2 are RGB on a
    ' 0.0-1.0 scale; the rest are ambient/diffuse/specular/shininess/
    ' transparency/emission.
    Dim g(8) As Double
    If isKey Then
        g(0) = KEY_R: g(1) = KEY_G: g(2) = KEY_B
    Else
        g(0) = STU_R: g(1) = STU_G: g(2) = STU_B
    End If
    g(3) = 1#
    g(4) = 1#
    g(5) = 0.4
    g(6) = 0.35
    g(7) = 0#
    g(8) = 0#

    Dim nBody As Long, okPart As Boolean, okP2M As Boolean, nRemoved As Long
    nBody = 0: okPart = False: okP2M = False: nRemoved = 0

    ' RealView appearances render on top of plain colors, so a part-level
    ' color change can be completely invisible. Turn RealView off for the
    ' capture; this is an application setting, not a file change.
    Err.Clear
    m.SetUserPreferenceToggle swEnableRealViewGraphics_c, False

    ' ---- 1. strip existing appearances that would mask our color ----
    ' Late-bound: these members vary by version, and an early-bound call
    ' to a missing member is a COMPILE error rather than a trappable one.
    Dim ext As Object
    Set ext = m.Extension
    Err.Clear
    nRemoved = ext.GetRenderMaterialsCount2(swThisDisplayState_c, "")
    If Err.Number = 0 And nRemoved > 0 Then
        Err.Clear
        ext.RemoveRenderMaterials2 swThisDisplayState_c, ""
    End If
    Err.Clear

    ' ---- 2. body level color: highest priority, beats part + material ----
    If Not pd Is Nothing Then
        Dim vBodies As Variant
        Err.Clear
        vBodies = pd.GetBodies2(swSolidBody_c, False)
        If IsArray(vBodies) Then
            Dim bi As Long
            For bi = LBound(vBodies) To UBound(vBodies)
                Dim oBody As Object          ' late-bound on purpose
                Set oBody = vBodies(bi)
                If Not oBody Is Nothing Then
                    Err.Clear
                    oBody.MaterialPropertyValues2 = g
                    If Err.Number <> 0 Then
                        Err.Clear
                        oBody.MaterialPropertyValues = g
                    End If
                    If Err.Number = 0 Then nBody = nBody + 1
                End If
            Next bi
        End If
    End If

    ' ---- 3. part level color ----
    If Not pd Is Nothing Then
        Err.Clear
        pd.SetMaterialPropertyValues2 g, swAllConfiguration_c, ""
        If Err.Number = 0 Then okPart = True
    End If
    If Not okPart Then
        Err.Clear
        m.MaterialPropertyValues = g
        If Err.Number = 0 Then okPart = True
    End If

    ' ---- 4. keys: glossy green appearance file on top, if located ----
    If isKey Then
        Dim p As String
        p = FindGreenP2M()
        If p <> "" Then
            Err.Clear
            ext.SetRenderMaterialName2 "", "", p
            If Err.Number = 0 Then okP2M = True
        End If

        ' Diagnostic breadcrumb - surfaces in the key table Notes column so a
        ' silent failure is visible instead of guessed at.
        errMsg = errMsg & "color[stripped=" & nRemoved & " bodies=" & nBody & _
                 " part=" & okPart & " p2m=" & okP2M & _
                 IIf(p = "", " p2mfile=NOTFOUND", "") & "]; "
    End If

    m.ForceRebuild3 False
    m.GraphicsRedraw2
    Err.Clear
    On Error GoTo 0
End Sub

' The .p2m lives under ProgramData on most installs, not Program
' Files, and the folder is version-stamped. Probe the likely spots.
Private Function FindGreenP2M() As String
    On Error Resume Next
    FindGreenP2M = ""

    Dim cands As Variant, c As Variant
    cands = Array( _
        GREEN_P2M, _
        "C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2026\graphics\Materials\plastic\low gloss\green low gloss plastic.p2m", _
        "C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2025\graphics\Materials\plastic\low gloss\green low gloss plastic.p2m", _
        "C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2024\graphics\Materials\plastic\low gloss\green low gloss plastic.p2m", _
        "C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2023\graphics\Materials\plastic\low gloss\green low gloss plastic.p2m")

    For Each c In cands
        If objFSO.FileExists(CStr(c)) Then
            FindGreenP2M = CStr(c)
            Exit Function
        End If
    Next c

    ' last resort: search the SolidWorks data tree for the file
    ' "base" is avoided as an identifier (Option Base); use rootPath.
    Dim rootPath As Variant, roots As Variant
    roots = Array("C:\ProgramData\SOLIDWORKS", _
                  "C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\data\graphics")
    For Each rootPath In roots
        If objFSO.FolderExists(CStr(rootPath)) Then
            Dim hit As String
            hit = HuntP2M(objFSO.GetFolder(CStr(rootPath)), 0)
            If hit <> "" Then
                FindGreenP2M = hit
                Exit Function
            End If
        End If
    Next rootPath
End Function

' Bounded recursive search - depth-limited so it cannot run away.
Private Function HuntP2M(ByVal folder As Object, ByVal depth As Long) As String
    On Error Resume Next
    HuntP2M = ""
    If depth > 6 Then Exit Function
    Dim f As Object, sf As Object
    For Each f In folder.Files
        If LCase$(f.Name) = "green low gloss plastic.p2m" Then
            HuntP2M = f.Path
            Exit Function
        End If
    Next f
    For Each sf In folder.SubFolders
        Dim hit As String
        hit = HuntP2M(sf, depth + 1)
        If hit <> "" Then
            HuntP2M = hit
            Exit Function
        End If
    Next sf
End Function

' ===========================================================
' OPEN ONE PART (always read-only, never saved)
' recIdx is the student record number, or 0 for a key part.
' ===========================================================
Private Function ReadPart(ByVal filePath As String, ByVal isKey As Boolean, ByVal recIdx As Long, _
    ByRef info As PartInfo) As Boolean

    ReadPart = False
    info.massG = 0: info.volMM3 = 0: info.mat = "": info.createdBy = ""
    info.underTxt = "": info.nUSk = 0: info.nUEnt = 0
    info.fixedTxt = "": info.nFix = 0
    info.errMsg = "": info.imgPath = ""
    info.gyr(0) = 0: info.gyr(1) = 0: info.gyr(2) = 0

    Dim ls As Long, lw As Long, wasOpen As Boolean
    Dim m As SldWorks.ModelDoc2
    On Error Resume Next
    ' A part the user already has open is read where it is: not recolored
    ' and not closed, so their window and any unsaved edits are untouched.
    wasOpen = Not (swApp.GetOpenDocumentByName(filePath) Is Nothing)
    Set m = swApp.OpenDoc6(filePath, swDocPART, swOpenDocOptions_Silent + swOpenDocOptions_ReadOnly, "", ls, lw)
    On Error GoTo 0
    If m Is Nothing Then
        info.errMsg = OpenStatusText(ls)
        Exit Function
    End If

    On Error Resume Next

    m.ForceRebuild3 False
    If Err.Number <> 0 Then info.errMsg = info.errMsg & "rebuild error; ": Err.Clear

    Dim mp As SldWorks.MassProperty
    Set mp = m.Extension.CreateMassProperty
    If Not mp Is Nothing Then
        mp.UseSystemUnits = True
        info.massG = mp.Mass * KG_TO_G
        info.volMM3 = mp.Volume * M3_TO_MM3
        ' radii of gyration: size and proportion, independent of material
        Dim pm As Variant, gj As Long, gt As Double
        pm = mp.PrincipleMomentsOfInertia
        If IsArray(pm) And mp.Mass > 0 Then
            For gj = 0 To 2
                info.gyr(gj) = SafeSqr(pm(LBound(pm) + gj) / mp.Mass) * 1000#
            Next gj
            For gj = 0 To 1
                If info.gyr(gj) > info.gyr(gj + 1) Then gt = info.gyr(gj): info.gyr(gj) = info.gyr(gj + 1): info.gyr(gj + 1) = gt
            Next gj
            If info.gyr(0) > info.gyr(1) Then gt = info.gyr(0): info.gyr(0) = info.gyr(1): info.gyr(1) = gt
        End If
    Else
        info.errMsg = info.errMsg & "no mass props; "
    End If

    Dim pd As SldWorks.PartDoc
    Set pd = m
    If Not pd Is Nothing Then info.mat = pd.GetMaterialPropertyName2("", "")

    Dim cpm As SldWorks.CustomPropertyManager
    Dim v1 As String, v2 As String
    Set cpm = m.Extension.CustomPropertyManager("")
    If Not cpm Is Nothing Then
        cpm.Get4 "CreatedBy", False, v1, v2
        If v2 <> "" Then info.createdBy = v2 Else info.createdBy = v1
    End If

    ScanSketches m, recIdx, info

    If photoMode Then
        ' Keys are shown green, submissions orange, so every image reads
        ' the same way as the overlay. The document is read-only and is
        ' closed without saving, so the color never reaches the file.
        If Not wasOpen Then ApplyPartColor m, pd, isKey, info.errMsg

        swApp.ActivateDoc3 m.GetTitle, False, 0, ls
        m.ShowNamedView2 "*Isometric", 7
        m.ViewZoomtofit2
        m.GraphicsRedraw2

        info.imgPath = ShotPath(filePath, IIf(isKey, "KEY_", ""), ".bmp")
        If info.imgPath <> "" Then
            ' clear any stale image so the existence test below is honest
            If objFSO.FileExists(info.imgPath) Then objFSO.DeleteFile info.imgPath, True
            Err.Clear
            m.SaveBMP info.imgPath, IMG_W, IMG_H
            Err.Clear
            ' SaveBMP returns False on several SolidWorks versions even when
            ' the bitmap is written correctly. Trust the filesystem, not the
            ' return value, or every image is silently discarded.
            If Not objFSO.FileExists(info.imgPath) Then
                info.imgPath = ""
                info.errMsg = info.errMsg & "screenshot failed; "
            End If
        End If
        Err.Clear
    End If

    ' CloseDoc discards the in-memory appearance change without prompting.
    If Not wasOpen Then swApp.CloseDoc m.GetTitle
    On Error GoTo 0
    ReadPart = True
End Function

' swFileLoadError_e in words, for the Errors column.
Private Function OpenStatusText(ByVal ls As Long) As String
    If (ls And 65536) <> 0 Then
        OpenStatusText = "another open file has the same name - close it in SolidWorks and re-run"
    ElseIf (ls And 2) <> 0 Then
        OpenStatusText = "file not found"
    ElseIf (ls And 8192) <> 0 Then
        OpenStatusText = "saved in a newer SolidWorks version"
    ElseIf (ls And 1024) <> 0 Then
        OpenStatusText = "not a valid part file"
    ElseIf (ls And 6291456) <> 0 Then
        OpenStatusText = "file is damaged and needs repair"
    Else
        OpenStatusText = "open status " & ls
    End If
End Function

' ===========================================================
' SKETCH SCAN - every sketch in the tree, each reported once.
' Sub-features are walked recursively: sketches can sit more than
' one level down (Hole Wizard placement sketches, for instance).
' Results land in the sc* accumulators, then in info.
' ===========================================================
Private Sub ScanSketches(ByVal m As SldWorks.ModelDoc2, ByVal recIdx As Long, ByRef info As PartInfo)
    scSeen = "|": scRec = recIdx
    scUnderTxt = "": scNUSk = 0: scNUEnt = 0
    scFixedTxt = "": scNFix = 0
    scCreatedBy = info.createdBy: scErr = ""

    On Error Resume Next
    Dim f As SldWorks.Feature, nxt As SldWorks.Feature
    Set f = m.FirstFeature
    Do While Not f Is Nothing
        WalkFeature f, 0
        Set nxt = Nothing
        Set nxt = f.GetNextFeature
        Set f = nxt
    Loop
    On Error GoTo 0

    info.underTxt = scUnderTxt: info.nUSk = scNUSk: info.nUEnt = scNUEnt
    info.fixedTxt = scFixedTxt: info.nFix = scNFix
    info.createdBy = scCreatedBy
    info.errMsg = info.errMsg & scErr
End Sub

Private Sub WalkFeature(ByVal f As SldWorks.Feature, ByVal depth As Long)
    On Error Resume Next
    VisitFeature f
    If depth >= 4 Then Exit Sub
    Dim subFeat As SldWorks.Feature, nxt As SldWorks.Feature
    Set subFeat = f.GetFirstSubFeature
    Do While Not subFeat Is Nothing
        WalkFeature subFeat, depth + 1
        Set nxt = Nothing
        Set nxt = subFeat.GetNextSubFeature
        Set subFeat = nxt
    Loop
End Sub

Private Sub VisitFeature(ByVal f As SldWorks.Feature)
    On Error Resume Next
    Dim fName As String
    fName = f.Name

    If scCreatedBy = "" Then
        Dim p1 As Long, p2 As Long
        p1 = InStrRev(fName, "_(")
        If p1 > 0 Then
            p2 = InStr(p1, fName, ")")
            If p2 > p1 + 2 Then scCreatedBy = Mid$(fName, p1 + 2, p2 - p1 - 2)
        End If
    End If

    Dim tn As String
    tn = LCase$(f.GetTypeName2)
    If tn <> "profilefeature" And tn <> "3dprofilefeature" Then Exit Sub
    ' a sketch shared by several features is reported once
    If InStr(1, scSeen, "|" & fName & "|", vbBinaryCompare) > 0 Then Exit Sub
    scSeen = scSeen & fName & "|"

    Dim sk As SldWorks.Sketch
    Set sk = f.GetSpecificFeature2
    If sk Is Nothing Then Exit Sub

    ' ---- entity status: segments first, then free-standing points ----
    Dim nTot As Long, nUnd As Long, nBad As Long, st As Long, i As Long
    Dim cLine As Long, cArc As Long, cEll As Long, cSpl As Long, cOth As Long, cCon As Long, cPt As Long
    Dim owned As String
    owned = "|"

    Dim segs As Variant, seg As SldWorks.SketchSegment
    segs = sk.GetSketchSegments
    If IsArray(segs) Then
        For i = LBound(segs) To UBound(segs)
            Set seg = Nothing
            Set seg = segs(i)
            If Not seg Is Nothing Then
                nTot = nTot + 1
                owned = owned & OwnedPointKeys(seg)
                st = 0
                st = seg.Status
                If st = ST_UNDER Then
                    nUnd = nUnd + 1
                    If seg.ConstructionGeometry Then
                        cCon = cCon + 1            ' e.g. center-rectangle diagonals
                    Else
                        Select Case seg.GetType
                            Case 0: cLine = cLine + 1
                            Case 1: cArc = cArc + 1
                            Case 2: cEll = cEll + 1
                            Case 3: cSpl = cSpl + 1
                            Case Else: cOth = cOth + 1
                        End Select
                    End If
                ElseIf st = ST_OVER Or st = ST_NOSOLUTION Or st = ST_INVALID Then
                    nBad = nBad + 1
                End If
            End If
        Next i
    End If

    ' Endpoints and centers already show through their segment's status;
    ' only points that belong to no segment are counted on their own.
    Dim pts As Variant, sp As SldWorks.SketchPoint
    pts = sk.GetSketchPoints2
    If IsArray(pts) Then
        For i = LBound(pts) To UBound(pts)
            Set sp = Nothing
            Set sp = pts(i)
            If Not sp Is Nothing Then
                If InStr(1, owned, "|" & PointKey(sp) & "|", vbBinaryCompare) = 0 Then
                    nTot = nTot + 1
                    st = 0
                    st = sp.Status
                    If st = ST_UNDER Then
                        nUnd = nUnd + 1
                        cPt = cPt + 1
                    ElseIf st = ST_OVER Or st = ST_NOSOLUTION Or st = ST_INVALID Then
                        nBad = nBad + 1
                    End If
                End If
            End If
        Next i
    End If

    ' ---- FIXED relations ----
    ' GetRelations takes a FILTER (swSketchRelationFilterType_e), not a
    ' relation type: read them all and test each one's type.
    Dim nFx As Long, fxEnt As String
    Dim relMgr As SldWorks.SketchRelationManager
    Err.Clear
    Set relMgr = sk.RelationManager
    If Err.Number <> 0 Or relMgr Is Nothing Then
        If InStr(scErr, "relation check failed") = 0 Then scErr = scErr & "relation check failed; "
        Err.Clear
    Else
        Dim rels As Variant, rel As SldWorks.SketchRelation
        rels = relMgr.GetRelations(REL_FILTER_ALL)
        If IsArray(rels) Then
            For i = LBound(rels) To UBound(rels)
                Set rel = Nothing
                Set rel = rels(i)
                If Not rel Is Nothing Then
                    If rel.GetRelationType = REL_FIXED Then
                        nFx = nFx + 1
                        fxEnt = fxEnt & RelEntityNames(rel)
                    End If
                End If
            Next i
        End If
    End If
    If Right$(fxEnt, 2) = ", " Then fxEnt = Left$(fxEnt, Len(fxEnt) - 2)

    ' ---- overall sketch status ----
    Dim skSt As Long
    Err.Clear
    skSt = -1
    skSt = sk.GetConstrainedStatus
    If Err.Number <> 0 Then
        If InStr(scErr, "status check failed") = 0 Then scErr = scErr & "status check failed; "
        Err.Clear
        skSt = -1
    End If

    If nTot = 0 And nFx = 0 Then Exit Sub        ' empty sketch

    Dim nm As String, stTxt As String, brk As String
    nm = BaseSketchName(fName)
    stTxt = StatusWord(skSt)
    If skSt = ST_FULL And nFx > 0 Then stTxt = stTxt & " (uses Fix)"
    brk = Breakdown(cLine, cArc, cEll, cSpl, cOth, cCon, cPt)

    If nUnd > 0 Then
        scNUSk = scNUSk + 1
        scNUEnt = scNUEnt + nUnd
        AddLine scUnderTxt, nm & ": " & nUnd & " of " & nTot & " (" & brk & ")"
    ElseIf skSt = ST_UNDER Then
        ' the sketch says under-defined but no single entity does
        scNUSk = scNUSk + 1
        AddLine scUnderTxt, nm & ": under-defined (entities not identified)"
    End If
    If nBad > 0 Or skSt = ST_OVER Or skSt = ST_NOSOLUTION Or skSt = ST_INVALID Then
        AddLine scUnderTxt, nm & ": " & UCase$(stTxt) & IIf(nBad > 0, " (" & nBad & " entities)", "")
    End If
    If nFx > 0 Then
        scNFix = scNFix + nFx
        AddLine scFixedTxt, nm & ": " & nFx & " (" & fxEnt & ")"
    End If

    ' one Sketch Detail row for anything worth a second look
    If scRec > 0 Then
        If nUnd > 0 Or nFx > 0 Or nBad > 0 Or (skSt <> ST_FULL And skSt <> -1) Then
            AddSketchRow scRec, nm, stTxt, nUnd, nTot, brk, nFx, fxEnt
        End If
    End If
End Sub

' "|a,b|c,d|" keys of the points a segment owns (ends, center, etc.)
' Each call is its own statement so one failure cannot drop the rest.
Private Function OwnedPointKeys(ByVal seg As SldWorks.SketchSegment) As String
    On Error Resume Next
    Dim s As String, j As Long, v As Variant
    Select Case seg.GetType
        Case 0
            Dim ln As SldWorks.SketchLine
            Set ln = seg
            s = s & PtKeyOf(ln.GetStartPoint2)
            s = s & PtKeyOf(ln.GetEndPoint2)
        Case 1
            Dim ac As SldWorks.SketchArc
            Set ac = seg
            s = s & PtKeyOf(ac.GetStartPoint2)
            s = s & PtKeyOf(ac.GetEndPoint2)
            s = s & PtKeyOf(ac.GetCenterPoint2)
        Case 2
            Dim el As SldWorks.SketchEllipse
            Set el = seg
            s = s & PtKeyOf(el.GetStartPoint2)
            s = s & PtKeyOf(el.GetEndPoint2)
            s = s & PtKeyOf(el.GetCenterPoint2)
            s = s & PtKeyOf(el.GetMajorPoint2)
            s = s & PtKeyOf(el.GetMinorPoint2)
        Case 3
            Dim spl As SldWorks.SketchSpline
            Set spl = seg
            v = spl.GetPoints2
            If IsArray(v) Then
                For j = LBound(v) To UBound(v)
                    s = s & PtKeyOf(v(j))
                Next j
            End If
        Case 5
            Dim pb As SldWorks.SketchParabola
            Set pb = seg
            s = s & PtKeyOf(pb.GetStartPoint2)
            s = s & PtKeyOf(pb.GetEndPoint2)
            s = s & PtKeyOf(pb.GetFocalPoint2)
            s = s & PtKeyOf(pb.GetApexPoint2)
    End Select
    OwnedPointKeys = s
End Function

Private Function PtKeyOf(ByVal o As Object) As String
    On Error Resume Next
    PtKeyOf = ""
    If o Is Nothing Then Exit Function
    Dim sp As SldWorks.SketchPoint
    Set sp = o
    If Not sp Is Nothing Then PtKeyOf = PointKey(sp) & "|"
End Function

Private Function PointKey(ByVal sp As SldWorks.SketchPoint) As String
    On Error Resume Next
    Dim v As Variant
    PointKey = "?"
    v = sp.GetID
    If IsArray(v) Then PointKey = CStr(v(LBound(v))) & "," & CStr(v(UBound(v)))
End Function

' "Line1, Line3, point, " - the entities a Fix relation holds.
Private Function RelEntityNames(ByVal rel As SldWorks.SketchRelation) As String
    On Error Resume Next
    Dim ents As Variant, j As Long, s As String
    Dim seg As SldWorks.SketchSegment
    ents = rel.GetEntities
    If IsArray(ents) Then
        For j = LBound(ents) To UBound(ents)
            Set seg = Nothing
            Err.Clear
            Set seg = ents(j)              ' fails for a point: stays Nothing
            If Err.Number = 0 And Not seg Is Nothing Then
                s = s & seg.GetName & ", "
            Else
                s = s & "point, "
            End If
        Next j
    End If
    Err.Clear
    RelEntityNames = s
End Function

Private Function StatusWord(ByVal st As Long) As String
    Select Case st
        Case 1: StatusWord = "unknown"
        Case ST_UNDER: StatusWord = "under-defined"
        Case ST_FULL: StatusWord = "fully defined"
        Case ST_OVER: StatusWord = "over-defined"
        Case ST_NOSOLUTION: StatusWord = "no solution"
        Case ST_INVALID: StatusWord = "invalid solution"
        Case 7: StatusWord = "autosolve off"
        Case Else: StatusWord = "status unavailable"
    End Select
End Function

Private Function Breakdown(ByVal cLine As Long, ByVal cArc As Long, ByVal cEll As Long, _
    ByVal cSpl As Long, ByVal cOth As Long, ByVal cCon As Long, ByVal cPt As Long) As String
    Dim s As String
    s = ""
    s = CountWord(s, cLine, "line", "lines")
    s = CountWord(s, cArc, "arc/circle", "arcs/circles")
    s = CountWord(s, cEll, "ellipse", "ellipses")
    s = CountWord(s, cSpl, "spline", "splines")
    s = CountWord(s, cOth, "other", "other")
    s = CountWord(s, cCon, "construction", "construction")
    s = CountWord(s, cPt, "point", "points")
    Breakdown = s
End Function

Private Function CountWord(ByVal s As String, ByVal n As Long, ByVal one As String, ByVal many As String) As String
    CountWord = s
    If n <= 0 Then Exit Function
    If s <> "" Then s = s & ", "
    If n = 1 Then CountWord = s & "1 " & one Else CountWord = s & n & " " & many
End Function

Private Sub AddLine(ByRef s As String, ByVal t As String)
    If s <> "" Then s = s & vbLf
    s = s & t
End Sub

Private Sub AddSketchRow(ByVal rec As Long, ByVal nm As String, ByVal stTxt As String, ByVal nUnd As Long, _
    ByVal nTot As Long, ByVal brk As String, ByVal nFx As Long, ByVal fxEnt As String)
    If nSd >= MAXSD Then Exit Sub
    nSd = nSd + 1
    sdRec(nSd) = rec: sdSketch(nSd) = nm: sdStatus(nSd) = stTxt
    sdUnder(nSd) = nUnd: sdTotal(nSd) = nTot: sdBreak(nSd) = brk
    sdFixed(nSd) = nFx: sdFixEnt(nSd) = fxEnt
End Sub

Private Function BaseSketchName(ByVal s As String) As String
    Dim p As Long
    p = InStrRev(s, "_(")
    If p > 1 Then BaseSketchName = Left$(s, p - 1) Else BaseSketchName = s
End Function

' ===========================================================
' KEY MATCHING
' ===========================================================
Private Sub MatchAllRecords()
    If keyCount = 0 Then Exit Sub
    Dim i As Long
    For i = 1 To nRec
        If Not rErr(i) Like "OPEN FAILED*" Then
            gLastFile = rFile(i)
            Dim nameIdx As Long, propIdx As Long, shapeIdx As Long
            nameIdx = MatchByName(StripStudentName(objFSO.GetBaseName(rFile(i)), rStu(i)))
            propIdx = MatchByProps(rMassG(i), rVolMM3(i))

            ' VBA does NOT short-circuit And/Or: both operands are always
            ' evaluated. DevOK must therefore be called only after nameIdx
            ' is known valid, or it indexes the key arrays with -1.
            Dim nameAgrees As Boolean
            nameAgrees = False
            If nameIdx >= 0 Then nameAgrees = DevOK(i, nameIdx, CHECK_TOL_PCT)

            If nameAgrees Then
                rKeyIdx(i) = nameIdx: rMethod(i) = "by name"
            ElseIf nameIdx >= 0 And propIdx >= 0 And propIdx <> nameIdx Then
                rKeyIdx(i) = propIdx: rMethod(i) = "by properties"
                rFlags(i) = rFlags(i) & "name suggests " & kFile(nameIdx) & " but properties match " & kFile(propIdx) & " (mislabeled?); "
            ElseIf nameIdx >= 0 Then
                rKeyIdx(i) = nameIdx: rMethod(i) = "by name"
            ElseIf propIdx >= 0 Then
                rKeyIdx(i) = propIdx: rMethod(i) = "by properties"
            ElseIf keyCount = 1 Then
                ' too far off to match by name or mass, but there is only
                ' one thing it can be: grade it against that
                rKeyIdx(i) = 0: rMethod(i) = "only key"
            Else
                shapeIdx = MatchByShape(i)
                If shapeIdx >= 0 Then rKeyIdx(i) = shapeIdx: rMethod(i) = "by shape (loose)"
            End If

            If rKeyIdx(i) >= 0 Then
                Dim k As Long, dM As Double, dV As Double
                k = rKeyIdx(i)
                dM = PctDev(rMassG(i), kMassG(k)): dV = PctDev(rVolMM3(i), kVolMM3(k))
                If dM <= MATCH_TOL_PCT And dV <= MATCH_TOL_PCT Then
                    rVerdict(i) = "MATCH"
                ElseIf dM <= CHECK_TOL_PCT And dV <= CHECK_TOL_PCT Then
                    rVerdict(i) = "CHECK"
                Else
                    rVerdict(i) = "MISMATCH"
                End If
                If Trim$(rMat(i)) <> "" And Trim$(kMat(k)) <> "" And LCase$(rMat(i)) <> LCase$(kMat(k)) Then
                    rFlags(i) = rFlags(i) & "wrong material (" & rMat(i) & " vs key " & kMat(k) & "); "
                End If
                ' a units slip scales every dimension by the same factor
                Dim sc As Double
                sc = ScaleFactor(i, k)
                If sc >= 1 Then
                    rFlags(i) = rFlags(i) & "SCALE: about " & Format$(sc, "0.0") & "x the key's size (units mix-up?); "
                ElseIf sc > 0 Then
                    rFlags(i) = rFlags(i) & "SCALE: about 1/" & Format$(1 / sc, "0.0") & " of the key's size (units mix-up?); "
                End If
            Else
                rVerdict(i) = "NO KEY"
            End If
        End If
    Next i
End Sub

Private Function DevOK(ByVal i As Long, ByVal k As Long, ByVal tol As Double) As Boolean
    DevOK = False
    If k < 0 Or k >= keyCount Then Exit Function
    If i < 1 Or i > nRec Then Exit Function
    DevOK = (PctDev(rMassG(i), kMassG(k)) <= tol And PctDev(rVolMM3(i), kVolMM3(k)) <= tol)
End Function

Private Function MatchByName(ByVal baseName As String) As Long
    MatchByName = -1
    Dim n As String
    n = NormalizeName(baseName)
    ' InStr(k, "") is 1: an empty or tiny name would "match" every key
    If Len(n) < 3 Then Exit Function
    Dim i As Long
    For i = 0 To keyCount - 1
        If n = kNorm(i) Then MatchByName = i: Exit Function
    Next i
    Dim best As Long, bestLen As Long
    best = -1: bestLen = 0
    For i = 0 To keyCount - 1
        If Len(kNorm(i)) >= 4 Then
            If InStr(n, kNorm(i)) > 0 Or InStr(kNorm(i), n) > 0 Then
                If Len(kNorm(i)) > bestLen Then best = i: bestLen = Len(kNorm(i))
            End If
        End If
    Next i
    MatchByName = best
End Function

' Uniform student/key size ratio from the radii of gyration, or 0 when
' the part is about the right size or is not simply a scaled copy.
Private Function ScaleFactor(ByVal i As Long, ByVal k As Long) As Double
    Dim j As Long, r(0 To 2) As Double, avg As Double
    ScaleFactor = 0
    avg = 0
    For j = 0 To 2
        If rGyr(i, j) <= 0 Or kGyr(k, j) <= 0 Then Exit Function
        r(j) = rGyr(i, j) / kGyr(k, j)
        avg = avg + r(j) / 3
    Next j
    If avg < 1.5 And avg > 1 / 1.5 Then Exit Function
    For j = 0 To 2
        If Abs(r(j) - avg) > 0.1 * avg Then Exit Function
    Next j
    ScaleFactor = avg
End Function

' "John Smith - quiz" -> " - quiz": the student's own name in the
' file says nothing about which key it is, and hides the part that does.
Private Function StripStudentName(ByVal fileBase As String, ByVal stu As String) As String
    Dim w As Variant, s As String
    s = fileBase
    If stu <> "" Then
        For Each w In Split(stu, " ")
            If Len(w) >= 2 Then s = Replace(s, CStr(w), "", 1, -1, vbTextCompare)
        Next w
    End If
    StripStudentName = s
End Function

' Nearest key by radii of gyration - overall size and proportion, blind
' to material, position and orientation. A loose last resort for parts
' too far off to match by name or mass when there are several keys.
Private Function MatchByShape(ByVal i As Long) As Long
    MatchByShape = -1
    If rGyr(i, 0) <= 0 Then Exit Function
    Dim k As Long, j As Long, d As Double, worst As Double, best As Double
    best = 1E+30
    For k = 0 To keyCount - 1
        If kGyr(k, 0) > 0 Then
            worst = 0
            For j = 0 To 2
                d = Abs(rGyr(i, j) - kGyr(k, j)) / kGyr(k, j)
                If d > worst Then worst = d
            Next j
            If worst < best Then best = worst: MatchByShape = k
        End If
    Next k
    If best > SHAPE_TOL Then MatchByShape = -1
End Function

Private Function MatchByProps(ByVal mG As Double, ByVal vm As Double) As Long
    MatchByProps = -1
    Dim i As Long, best As Long, bestDev As Double
    best = -1: bestDev = 1E+30
    For i = 0 To keyCount - 1
        Dim d As Double
        d = PctDev(mG, kMassG(i)) + PctDev(vm, kVolMM3(i))
        If d < bestDev Then bestDev = d: best = i
    Next i
    If best >= 0 And bestDev <= CHECK_TOL_PCT * 2 Then MatchByProps = best
End Function

Private Function NormalizeName(ByVal s As String) As String
    Dim i As Long, c As String, out As String
    s = LCase$(s)
    For i = 1 To Len(s)
        c = Mid$(s, i, 1)
        If (c >= "a" And c <= "z") Or (c >= "0" And c <= "9") Then out = out & c
    Next i
    out = Replace(out, "lab0", "lab")
    out = Replace(out, "key", "")
    out = Replace(out, "group", "g")
    out = Replace(out, "pt", "g")
    NormalizeName = out
End Function

Private Function PctDev(ByVal v As Double, ByVal ref As Double) As Double
    If ref = 0 Then
        PctDev = IIf(v = 0, 0, 100)
    Else
        PctDev = Abs(v - ref) / Abs(ref) * 100#
    End If
End Function

' ===========================================================
' CHEAT CHECKS
' ===========================================================
Private Sub RunCheatChecks()
    Dim i As Long, j As Long

    For i = 1 To nRec
        Dim cb As String
        cb = LettersOnly(rCreatedBy(i))
        If cb <> "" And rStu(i) <> "" Then
            If Len(cb) >= 2 Then
                If InitialScore(cb, rStu(i)) < 2 Then
                    rFlags(i) = rFlags(i) & "username '" & rCreatedBy(i) & "' doesn't fit student initials; "
                End If
            End If
        End If
    Next i

    For i = 1 To nRec
        If rCreatedBy(i) <> "" Then
            Dim others As String
            others = ""
            For j = 1 To nRec
                If j <> i And LCase$(rCreatedBy(j)) = LCase$(rCreatedBy(i)) _
                   And rStu(j) <> rStu(i) And rStu(j) <> "" Then
                    If InStr(others, rStu(j)) = 0 Then others = others & rStu(j) & ", "
                End If
            Next j
            If others <> "" Then
                rFlags(i) = rFlags(i) & "SHARED FILE? username '" & rCreatedBy(i) & "' also in: " & Left$(others, Len(others) - 2) & "; "
            End If
        End If
    Next i

    For i = 1 To nRec
        For j = i + 1 To nRec
            If rStu(i) <> rStu(j) And rStu(i) <> "" And rStu(j) <> "" Then
                If Abs(DateDiff("s", rStamp(i), rStamp(j))) = 0 Then
                    If InStr(rFlags(i), "same timestamp") = 0 Then _
                        rFlags(i) = rFlags(i) & "same timestamp as " & rStu(j) & "'s " & rFile(j) & "; "
                    If InStr(rFlags(j), "same timestamp") = 0 Then _
                        rFlags(j) = rFlags(j) & "same timestamp as " & rStu(i) & "'s " & rFile(i) & "; "
                End If
            End If
        Next j
    Next i
End Sub

Private Function LettersOnly(ByVal s As String) As String
    Dim i As Long, c As String, out As String
    s = LCase$(s)
    For i = 1 To Len(s)
        c = Mid$(s, i, 1)
        If c >= "a" And c <= "z" Then out = out & c
    Next i
    LettersOnly = out
End Function

Private Function InitialScore(ByVal cb As String, ByVal fullName As String) As Long
    Dim words() As String, i As Long, j As Long, score As Long
    words = Split(LCase$(fullName), " ")
    Dim used() As Boolean
    ReDim used(0 To UBound(words))
    score = 0
    For i = 1 To Len(cb)
        For j = 0 To UBound(words)
            If Not used(j) Then
                If Len(words(j)) > 0 Then
                    If Left$(words(j), 1) = Mid$(cb, i, 1) Then
                        score = score + 1: used(j) = True: Exit For
                    End If
                End If
            End If
        Next j
    Next i
    If Len(cb) = 1 And score = 1 Then score = 2
    InitialScore = score
End Function

' ===========================================================
' PHASE 3 - 3D OVERLAY (mode 3)
' Each submission is moved onto its key. Students model square to the
' planes, so only square turns are tried - never "best fit" angles,
' which tilt a part with mistakes a few degrees off:
'   1. "as modeled" (no move) is scored first and kept on a tie
'   2. orientation: the 24 square turns (another sketch plane, flipped
'      end for end) and each turned 45 degrees are ranked by how well
'      the turned part matches the key's moments of inertia and
'      bounding box; the best few are scored with centers of mass
'      matched
'   3. position: centers of mass only coincide when the part is
'      complete, so each axis also tries origin and the bounding-box
'      low end, center and high end
' The score is always the key/student intersection volume - the most
' student material inside the key.
' The aligned pair is then split with boolean operations (the API
' form of Combine: common / subtract) into COMMON, MISSING (key
' only) and EXTRA (student only) bodies in a new third part.
' All work happens on in-memory body copies taken from read-only
' documents, so neither the key nor the student file is touched,
' and the key is never open while a student part is.
' ===========================================================
Private Sub RunOverlays()
    Dim i As Long, k As Long, nTodo As Long
    nTodo = 0
    For i = 1 To nRec
        If rKeyIdx(i) >= 0 Then nTodo = nTodo + 1
    Next i
    If nTodo = 0 Then Exit Sub

    Set swMath = swApp.GetMathUtility
    progTotal = nTodo: progDone = 0
    StartProgress "Building 3D overlays"
    swApp.CommandInProgress = True

    Dim gk As GeomInfo, keyOK As Boolean, eTxt As String
    For k = 0 To keyCount - 1
        If CountMatched(k) > 0 Then
            gLastFile = kPath(k)
            keyOK = LoadGeom(kPath(k), gk)
            For i = 1 To nRec
                If rKeyIdx(i) = k Then
                    gLastFile = rPath(i)
                    StepProgress "Overlay: " & rStu(i) & " - " & rFile(i)
                    If keyOK Then
                        ' SolidWorks geometry calls fail now and then for no
                        ' repeatable reason; a second attempt clears it.
                        If Not OverlayOne(i, gk, eTxt) Then
                            If Not OverlayOne(i, gk, eTxt) Then
                                rErr(i) = rErr(i) & eTxt
                                rAlign(i) = "failed"
                            End If
                        End If
                    Else
                        rAlign(i) = "not done - key: " & gk.note
                    End If
                End If
            Next i
            Set gk.bodies = Nothing
        End If
    Next k

    swApp.CommandInProgress = False
    EndProgress
End Sub

' Fills the record's overlay fields. Nothing is written to the record
' until the end, so a failed attempt can simply be run again.
' Returns False only on an error (message in errTxt).
Private Function OverlayOne(ByVal i As Long, ByRef gk As GeomInfo, ByRef errTxt As String) As Boolean
    Dim gs As GeomInfo, stp As String
    OverlayOne = False
    errTxt = ""
    On Error GoTo Fail

    stp = "reading student bodies"
    If Not LoadGeom(rPath(i), gs) Then
        rAlign(i) = "not done - " & gs.note
        OverlayOne = True
        Exit Function
    End If

    ' ---- candidate orientations, ranked by inertia and box agreement ----
    Dim cr() As Double, cd() As Double, order() As Long, nC As Long
    stp = "ranking orientations"
    nC = BuildCandidates(gk, gs, cr, cd)
    order = RankCandidates(cd, nC)

    Dim xf() As Double, t() As Double, bt() As Double, bAnc() As Long
    Dim vk As Double, vs As Double, tieTol As Double
    Dim score As Double, bestScore As Double, bestC As Long
    Dim j As Long, c As Long, a As Long, ax As Long, tried As Long, sweep As Long
    Dim dmin As Double, moved As Boolean
    ReDim xf(0 To 11): ReDim t(0 To 2): ReDim bt(0 To 2): ReDim bAnc(0 To 2)
    vk = gk.vol: vs = gs.vol
    tieTol = 0.0001 * vk
    If vs < vk Then tieTol = 0.0001 * vs

    ' ---- 1. as modeled: no turn, origin on origin ----
    stp = "testing as modeled"
    bestC = 0
    For ax = 0 To 2
        bt(ax) = 0: bAnc(ax) = ANC_ORIGIN
    Next ax
    bestScore = ScoreAt(cr, 0, bt, gk, gs, xf)

    ' ---- 2. orientation: the best-ranked turns, centers of mass matched ----
    If Not NearlyIdentical(bestScore, vk, vs) Then
        dmin = cd(order(0))
        tried = 0
        For j = 0 To nC - 1
            c = order(j)
            If tried >= OVL_MAX_TRY Then Exit For
            If tried >= 4 And cd(c) > dmin + OVL_TENSOR_TOL Then Exit For
            tried = tried + 1
            stp = "testing orientation " & c
            For ax = 0 To 2
                t(ax) = Anchor(cr, c, ax, ANC_COM, gk, gs)
            Next ax
            score = ScoreAt(cr, c, t, gk, gs, xf)
            If score > bestScore + tieTol Then
                bestScore = score: bestC = c
                For ax = 0 To 2
                    bt(ax) = t(ax): bAnc(ax) = ANC_COM
                Next ax
                If NearlyIdentical(bestScore, vk, vs) Then Exit For
            End If
        Next j
    End If

    ' ---- 3. position, one axis at a time ----
    ' Centers of mass only coincide when the part is complete. Each axis
    ' also tries origin and the box ends, keeping whichever puts the most
    ' student material inside the key.
    For sweep = 1 To 2
        If NearlyIdentical(bestScore, vk, vs) Then Exit For
        moved = False
        For ax = 0 To 2
            For a = ANC_ORIGIN To ANC_HI
                If a <> bAnc(ax) Then
                    t(0) = bt(0): t(1) = bt(1): t(2) = bt(2)
                    t(ax) = Anchor(cr, bestC, ax, a, gk, gs)
                    If Abs(t(ax) - bt(ax)) > 0.0000001 Then
                        stp = "placing along axis " & ax
                        score = ScoreAt(cr, bestC, t, gk, gs, xf)
                        If score > bestScore + tieTol Then
                            bestScore = score
                            bt(ax) = t(ax): bAnc(ax) = a
                            moved = True
                        End If
                    End If
                End If
            Next a
        Next ax
        If Not moved Then Exit For
    Next sweep

    ' ---- 4. fine position, for parts that still overlap poorly ----
    ' Slide along each axis in shrinking steps (about 10 mm down to under
    ' half a millimeter), keeping any move that puts more of the student
    ' inside the key. Translation only - the turn stays square.
    If 100# * bestScore / (vk + vs - bestScore) < OVL_REFINE_BELOW Then
        Dim stepSz As Double, span As Double, ex As Double, ey As Double, ez As Double
        Dim dirn As Long, evals As Long
        span = 0
        For ax = 0 To 2
            UnitAxis ax, ex, ey, ez
            If Reach(gk, ex, ey, ez) + Reach(gk, -ex, -ey, -ez) > span Then
                span = Reach(gk, ex, ey, ez) + Reach(gk, -ex, -ey, -ez)
            End If
        Next ax
        stepSz = span / 8
        evals = 0
        Do While stepSz >= 0.0004 And evals < OVL_REFINE_EVALS
            moved = False
            For ax = 0 To 2
                For dirn = -1 To 1 Step 2
                    t(0) = bt(0): t(1) = bt(1): t(2) = bt(2)
                    t(ax) = bt(ax) + dirn * stepSz
                    stp = "fine positioning"
                    score = ScoreAt(cr, bestC, t, gk, gs, xf)
                    evals = evals + 1
                    If score > bestScore + tieTol Then
                        bestScore = score
                        bt(ax) = t(ax): bAnc(ax) = ANC_FIT
                        moved = True
                        Exit For
                    End If
                Next dirn
            Next ax
            If Not moved Then stepSz = stepSz / 3
        Loop
    End If

    ' ---- split the winning placement into common / missing / extra ----
    Dim sAl As Collection, cCom As Collection, cMis As Collection, cXtr As Collection, nFail As Long
    stp = "splitting common/missing/extra"
    SetXf cr, bestC, bt, xf
    Set sAl = XformCopies(gs.bodies, xf)
    nFail = 0
    gBoolCodes = ""
    Set cCom = IntersectAll(gk.bodies, sAl, nFail)
    Set cMis = SubtractAll(gk.bodies, sAl, nFail)
    Set cXtr = SubtractAll(sAl, gk.bodies, nFail)

    Dim vc As Double, vm As Double, ve As Double, iou As Double, note As String, flg As String
    Dim minV As Double
    stp = "measuring"
    minV = 0.000001 * vk                     ' a millionth of the key...
    If minV < 0.00000000001 Then minV = 0.00000000001   ' ...or 0.01 mm3
    Set cCom = DropSlivers(cCom, minV)
    Set cMis = DropSlivers(cMis, minV)
    Set cXtr = DropSlivers(cXtr, minV)
    vc = VolOf(cCom): vm = VolOf(cMis): ve = VolOf(cXtr)

    If nFail > 0 Then
        Dim codes As String
        codes = "unknown"
        If Len(gBoolCodes) > 2 Then codes = Replace(Mid$(gBoolCodes, 2, Len(gBoolCodes) - 2), "||", ", ")
        note = note & "overlay: " & nFail & " boolean operation(s) failed (SW code " & codes & _
               "), some missing/extra regions not drawn; "
        ' the whole parts are known, so the numbers still come out right
        vm = vk - vc: If vm < 0 Then vm = 0
        ve = vs - vc: If ve < 0 Then ve = 0
    ElseIf Abs(vc + vm - vk) > 0.005 * vk Or Abs(vc + ve - vs) > 0.005 * vs Then
        ' the pieces must add back up to each whole part
        note = note & "overlay volumes do not reconcile (check the overlay part); "
    End If
    If vc + vm + ve > 0 Then iou = 100# * vc / (vc + vm + ve) Else iou = 0

    ' Weighing right but shaped wrong is exactly what mass checks miss.
    If (rVerdict(i) = "MATCH" Or rVerdict(i) = "CHECK") And iou < OVL_CHECK_PCT Then
        flg = flg & "mass matches key but SHAPE DIFFERS (overlap " & Format$(iou, "0.0") & "%); "
    End If
    ' And the reverse: right shape, wrong numbers.
    If rVerdict(i) = "MISMATCH" And iou >= OVL_OK_PCT Then
        flg = flg & "shape matches key (overlap " & Format$(iou, "0.0") & _
            "%) - mass/volume gap is material, overlapping bodies or overridden mass; "
    End If

    ' ---- commit ----
    rIoU(i) = iou
    rMissMM3(i) = vm * M3_TO_MM3
    rExtraMM3(i) = ve * M3_TO_MM3
    rAlign(i) = AlignText(cr, bestC, bAnc)
    rFlags(i) = rFlags(i) & flg
    rErr(i) = rErr(i) & note
    OverlayOne = True

    ' MakeOverlayPart traps its own errors and notes them in rErr
    rOvlImg(i) = MakeOverlayPart(i, cCom, cMis, cXtr, gk.bodies, sAl)
    Exit Function

Fail:
    errTxt = "overlay error " & Err.Number & " while " & stp & ": " & Err.Description & "; "
    OverlayOne = False
End Function

Private Function NearlyIdentical(ByVal common As Double, ByVal vk As Double, ByVal vs As Double) As Boolean
    NearlyIdentical = False
    If vk + vs - common <= 0 Then Exit Function
    NearlyIdentical = (common / (vk + vs - common) >= 0.9999)
End Function

' Opens a part read-only and invisible, copies its solid bodies,
' closes it, and fuses overlapping bodies so no volume counts twice.
Private Function LoadGeom(ByVal filePath As String, ByRef g As GeomInfo) As Boolean
    LoadGeom = False
    Set g.bodies = New Collection
    Set g.sup = CreateObject("Scripting.Dictionary")
    g.vol = 0: g.note = ""

    Dim ls As Long, lw As Long, m As SldWorks.ModelDoc2, wasOpen As Boolean
    On Error Resume Next
    wasOpen = Not (swApp.GetOpenDocumentByName(filePath) Is Nothing)
    swApp.DocumentVisible False, swDocPART
    Set m = swApp.OpenDoc6(filePath, swDocPART, swOpenDocOptions_Silent + swOpenDocOptions_ReadOnly, "", ls, lw)
    swApp.DocumentVisible True, swDocPART
    If m Is Nothing Then
        g.note = "could not open: " & OpenStatusText(ls)
        Exit Function
    End If
    m.ForceRebuild3 False

    Dim pd As SldWorks.PartDoc, vb As Variant, j As Long
    Dim b As SldWorks.Body2, cP As SldWorks.Body2, raw As Collection
    Set raw = New Collection
    Set pd = m
    vb = pd.GetBodies2(SOLID_BODY, False)
    If IsArray(vb) Then
        For j = LBound(vb) To UBound(vb)
            Set b = Nothing: Set cP = Nothing
            Set b = vb(j)
            If Not b Is Nothing Then Set cP = b.Copy
            If Not cP Is Nothing Then raw.Add cP
        Next j
    End If
    ' the copies outlive the document; one the user already had open stays
    If Not wasOpen Then swApp.CloseDoc m.GetTitle
    Err.Clear
    On Error GoTo 0

    If raw.Count = 0 Then
        g.note = "no solid body"
        Exit Function
    End If
    Set g.bodies = UnionAll(raw)
    If Not GeomOf(g) Then
        g.note = "mass properties failed"
        Exit Function
    End If
    LoadGeom = True
End Function

' Fuses bodies that touch or overlap; disjoint bodies stay separate.
Private Function UnionAll(ByVal raw As Collection) As Collection
    Dim out As Collection, b As Variant, merged As Object, res As Variant, ok As Long, j As Long
    Set out = New Collection
    For Each b In raw
        Set merged = b
        j = 1
        Do While j <= out.Count
            res = BoolOp(out(j), merged, BOOL_ADD, ok)
            If ok = 0 And IsArray(res) Then
                If UBound(res) = LBound(res) Then
                    ' fused into one: drop the old piece and rescan
                    Set merged = res(LBound(res))
                    out.Remove j
                    j = 0
                End If
            End If
            j = j + 1
        Loop
        out.Add merged
    Next b
    Set UnionAll = out
End Function

' Volume, center of mass and second moment of volume, combined over
' all bodies with the parallel-axis theorem. GetMassProperties returns
' [cx cy cz vol area mass Ixx Iyy Izz Ixy Izx Iyz] about each body's own
' center of mass, products of inertia as +integral(xy).
Private Function GeomOf(ByRef g As GeomInfo) As Boolean
    GeomOf = False
    On Error GoTo Fail
    Dim n As Long, i As Long, a As Long, c As Long
    Dim b As Variant, bb As SldWorks.Body2, pv() As Variant
    n = g.bodies.Count
    ReDim pv(1 To n)
    g.vol = 0
    For a = 0 To 2
        g.com(a) = 0
    Next a
    i = 0
    For Each b In g.bodies
        i = i + 1
        Set bb = b
        pv(i) = bb.GetMassProperties(1#)
        g.vol = g.vol + pv(i)(3)
        For a = 0 To 2
            g.com(a) = g.com(a) + pv(i)(3) * pv(i)(a)
        Next a
    Next b
    If g.vol <= 0 Then Exit Function
    For a = 0 To 2
        g.com(a) = g.com(a) / g.vol
    Next a

    For a = 0 To 2
        For c = 0 To 2
            g.cov(a, c) = 0
        Next c
    Next a
    Dim v As Double, ixx As Double, iyy As Double, izz As Double, d(0 To 2) As Double
    For i = 1 To n
        v = pv(i)(3): ixx = pv(i)(6): iyy = pv(i)(7): izz = pv(i)(8)
        g.cov(0, 0) = g.cov(0, 0) + (iyy + izz - ixx) / 2
        g.cov(1, 1) = g.cov(1, 1) + (ixx + izz - iyy) / 2
        g.cov(2, 2) = g.cov(2, 2) + (ixx + iyy - izz) / 2
        g.cov(0, 1) = g.cov(0, 1) + pv(i)(9): g.cov(1, 0) = g.cov(1, 0) + pv(i)(9)
        g.cov(0, 2) = g.cov(0, 2) + pv(i)(10): g.cov(2, 0) = g.cov(2, 0) + pv(i)(10)
        g.cov(1, 2) = g.cov(1, 2) + pv(i)(11): g.cov(2, 1) = g.cov(2, 1) + pv(i)(11)
        For a = 0 To 2
            d(a) = pv(i)(a) - g.com(a)
        Next a
        For a = 0 To 2
            For c = 0 To 2
                g.cov(a, c) = g.cov(a, c) + v * d(a) * d(c)
            Next c
        Next a
    Next i
    GeomOf = True
    Exit Function
Fail:
    GeomOf = False
End Function

' Candidate rotations R (student -> key, column-vector form, row-major
' in cr(c, 0..8)): the 24 ways to square a part to the planes, then
' (OVL_TRY_45) the same turned 45 degrees about each axis. Students
' model square to the planes, so nothing in between is tried: a part
' with mistakes would otherwise "fit" best a few degrees off.
' cd(c) ranks them by how well the turned student matches the key's
' inertia and bounding box. Candidate 0 is "no rotation".
Private Function BuildCandidates(ByRef gk As GeomInfo, ByRef gs As GeomInfo, ByRef cr() As Double, ByRef cd() As Double) As Long
    ReDim cr(0 To 7 * N_AXIS_ROT - 1, 0 To 8)
    ReDim cd(0 To 7 * N_AXIS_ROT - 1)
    Dim n As Long, p As Long, sMask As Long, i As Long, j As Long, l As Long
    Dim perm As Variant, par As Variant, sg(0 To 2) As Long
    perm = Array(Array(0, 1, 2), Array(0, 2, 1), Array(1, 0, 2), Array(1, 2, 0), Array(2, 0, 1), Array(2, 1, 0))
    par = Array(1, -1, -1, 1, 1, -1)
    n = 0

    ' 24 square rotations: signed permutations with determinant +1
    For p = 0 To 5
        For sMask = 0 To 7
            If (sMask And 1) <> 0 Then sg(0) = -1 Else sg(0) = 1
            If (sMask And 2) <> 0 Then sg(1) = -1 Else sg(1) = 1
            If (sMask And 4) <> 0 Then sg(2) = -1 Else sg(2) = 1
            If par(p) * sg(0) * sg(1) * sg(2) = 1 Then
                For i = 0 To 8
                    cr(n, i) = 0
                Next i
                For i = 0 To 2
                    cr(n, 3 * i + perm(p)(i)) = sg(i)
                Next i
                n = n + 1
            End If
        Next sMask
    Next p

    ' each of those turned 45 degrees about a key axis (duplicates dropped)
    If OVL_TRY_45 Then
        Dim c0 As Long, ax As Long, turn As Long, h As Double, acc As Double
        Dim r45() As Double, m() As Double
        ReDim r45(0 To 8): ReDim m(0 To 8)
        h = Sqr(0.5)
        For c0 = 0 To N_AXIS_ROT - 1
            For ax = 0 To 2
                For turn = -1 To 1 Step 2
                    For i = 0 To 8
                        r45(i) = 0
                    Next i
                    r45(4 * ax) = 1
                    Select Case ax
                        Case 0: r45(4) = h: r45(5) = -turn * h: r45(7) = turn * h: r45(8) = h
                        Case 1: r45(0) = h: r45(2) = turn * h: r45(6) = -turn * h: r45(8) = h
                        Case Else: r45(0) = h: r45(1) = -turn * h: r45(3) = turn * h: r45(4) = h
                    End Select
                    For i = 0 To 2
                        For j = 0 To 2
                            acc = 0
                            For l = 0 To 2
                                acc = acc + r45(3 * i + l) * cr(c0, 3 * l + j)
                            Next l
                            m(3 * i + j) = acc
                        Next j
                    Next i
                    If Not IsKnownRot(cr, n, m) Then
                        For i = 0 To 8
                            cr(n, i) = m(i)
                        Next i
                        n = n + 1
                    End If
                Next turn
            Next ax
        Next c0
    End If

    For p = 0 To n - 1
        cd(p) = TensorDist(cr, p, gs, gk) + ExtentDist(cr, p, gs, gk)
        If p >= N_AXIS_ROT Then cd(p) = cd(p) + 0.02     ' square wins a tie
    Next p
    BuildCandidates = n
End Function

Private Function IsKnownRot(ByRef cr() As Double, ByVal n As Long, ByRef m() As Double) As Boolean
    Dim c As Long, i As Long, same As Boolean
    IsKnownRot = False
    For c = 0 To n - 1
        same = True
        For i = 0 To 8
            If Abs(cr(c, i) - m(i)) > 0.000001 Then
                same = False
                Exit For
            End If
        Next i
        If same Then
            IsKnownRot = True
            Exit Function
        End If
    Next c
End Function

' || R Cs R^T - Ck || / || Ck ||  : 0 when the turned student spreads
' its volume exactly like the key does.
Private Function TensorDist(ByRef cr() As Double, ByVal c As Long, ByRef gs As GeomInfo, ByRef gk As GeomInfo) As Double
    Dim i As Long, j As Long, a As Long, b As Long, m As Double, num As Double, den As Double
    num = 0: den = 0
    For i = 0 To 2
        For j = 0 To 2
            m = 0
            For a = 0 To 2
                For b = 0 To 2
                    m = m + cr(c, 3 * i + a) * gs.cov(a, b) * cr(c, 3 * j + b)
                Next b
            Next a
            m = m - gk.cov(i, j)
            num = num + m * m
            den = den + gk.cov(i, j) * gk.cov(i, j)
        Next j
    Next i
    If den <= 0 Then TensorDist = 1E+30 Else TensorDist = SafeSqr(num / den)
End Function

' How far the turned student's bounding box is from the key's, relative
' to the key's size. Inertia cannot tell 0 from 45 degrees on a near-
' square part; the box can.
Private Function ExtentDist(ByRef cr() As Double, ByVal c As Long, ByRef gs As GeomInfo, ByRef gk As GeomInfo) As Double
    Dim ax As Long, ex As Double, ey As Double, ez As Double, rx As Double, ry As Double, rz As Double
    Dim ke As Double, se As Double, num As Double, den As Double
    num = 0: den = 0
    For ax = 0 To 2
        UnitAxis ax, ex, ey, ez
        rx = cr(c, 3 * ax): ry = cr(c, 3 * ax + 1): rz = cr(c, 3 * ax + 2)
        ke = Reach(gk, ex, ey, ez) + Reach(gk, -ex, -ey, -ez)
        se = Reach(gs, rx, ry, rz) + Reach(gs, -rx, -ry, -rz)
        num = num + Abs(se - ke)
        den = den + ke
    Next ax
    If den <= 0 Then ExtentDist = 0 Else ExtentDist = num / den
End Function

Private Sub UnitAxis(ByVal ax As Long, ByRef ex As Double, ByRef ey As Double, ByRef ez As Double)
    ex = 0: ey = 0: ez = 0
    Select Case ax
        Case 0: ex = 1
        Case 1: ey = 1
        Case Else: ez = 1
    End Select
End Sub

' How far the part reaches along unit direction (dx,dy,dz): the support
' function. It gives the bounding box in any candidate frame without
' copying or moving a body. Cached per direction.
Private Function Reach(ByRef g As GeomInfo, ByVal dx As Double, ByVal dy As Double, ByVal dz As Double) As Double
    Dim dirKey As String, b As Variant, bb As SldWorks.Body2
    Dim ox As Double, oy As Double, oz As Double, v As Double, best As Double
    dirKey = Format$(dx, "0.0000") & "," & Format$(dy, "0.0000") & "," & Format$(dz, "0.0000")
    If g.sup.Exists(dirKey) Then
        Reach = g.sup(dirKey)
        Exit Function
    End If
    On Error Resume Next
    best = -1E+30
    For Each b In g.bodies
        Set bb = b
        If bb.GetExtremePoint(dx, dy, dz, ox, oy, oz) Then
            v = ox * dx + oy * dy + oz * dz
            If v > best Then best = v
        End If
    Next b
    If best < -1E+29 Then best = 0
    g.sup.Add dirKey, best
    Reach = best
End Function

' Translation along key axis ax that lines the turned student up with
' the key by one reference: origin, center of mass, or the low end,
' middle or high end of the bounding box. An incomplete part has its
' center of mass in the wrong place but usually one box end right.
Private Function Anchor(ByRef cr() As Double, ByVal c As Long, ByVal ax As Long, ByVal a As Long, _
    ByRef gk As GeomInfo, ByRef gs As GeomInfo) As Double
    Dim ex As Double, ey As Double, ez As Double, rx As Double, ry As Double, rz As Double
    Dim kLo As Double, kHi As Double, sLo As Double, sHi As Double
    ' row ax of R: the student direction that ends up along key axis ax
    rx = cr(c, 3 * ax): ry = cr(c, 3 * ax + 1): rz = cr(c, 3 * ax + 2)
    If a = ANC_ORIGIN Then
        Anchor = 0
        Exit Function
    End If
    If a = ANC_COM Then
        Anchor = gk.com(ax) - (rx * gs.com(0) + ry * gs.com(1) + rz * gs.com(2))
        Exit Function
    End If
    UnitAxis ax, ex, ey, ez
    kHi = Reach(gk, ex, ey, ez): kLo = -Reach(gk, -ex, -ey, -ez)
    sHi = Reach(gs, rx, ry, rz): sLo = -Reach(gs, -rx, -ry, -rz)
    Select Case a
        Case ANC_LO: Anchor = kLo - sLo
        Case ANC_HI: Anchor = kHi - sHi
        Case Else: Anchor = ((kLo + kHi) - (sLo + sHi)) / 2
    End Select
End Function

Private Function AnchorWord(ByVal a As Long) As String
    Select Case a
        Case ANC_ORIGIN: AnchorWord = "origin"
        Case ANC_COM: AnchorWord = "center of mass"
        Case ANC_LO: AnchorWord = "box low end"
        Case ANC_MID: AnchorWord = "box center"
        Case ANC_HI: AnchorWord = "box high end"
        Case Else: AnchorWord = "best fit"
    End Select
End Function

' Candidate indices by mismatch; stable, so on a tie the simpler turn
' (generated first) stays ahead.
Private Function RankCandidates(ByRef cd() As Double, ByVal n As Long) As Long()
    Dim o() As Long, i As Long, j As Long, t As Long
    ReDim o(0 To n - 1)
    For i = 0 To n - 1
        o(i) = i
    Next i
    For i = 1 To n - 1
        t = o(i)
        j = i - 1
        Do While j >= 0
            If cd(o(j)) <= cd(t) + 0.000000001 Then Exit Do
            o(j + 1) = o(j)
            j = j - 1
        Loop
        o(j + 1) = t
    Next i
    RankCandidates = o
End Function

' xf(0..8) = rotation c (row-major), xf(9..11) = translation t.
Private Sub SetXf(ByRef cr() As Double, ByVal c As Long, ByRef t() As Double, ByRef xf() As Double)
    Dim i As Long
    For i = 0 To 8
        xf(i) = cr(c, i)
    Next i
    xf(9) = t(0): xf(10) = t(1): xf(11) = t(2)
End Sub

' Key/student intersection volume for one placement.
Private Function ScoreAt(ByRef cr() As Double, ByVal c As Long, ByRef t() As Double, _
    ByRef gk As GeomInfo, ByRef gs As GeomInfo, ByRef xf() As Double) As Double
    SetXf cr, c, t, xf
    ScoreAt = IntersectVol(gk.bodies, gs.bodies, xf)
End Function

' SolidWorks stores the rotation transposed: element (3*i + j) of the
' transform array is R(j, i) for a column-vector rotation R. Then the
' translation, the scale, and three unused entries.
Private Function MakeXform(ByRef xf() As Double) As SldWorks.MathTransform
    Dim a(0 To 15) As Double, i As Long, j As Long, v As Variant
    For i = 0 To 2
        For j = 0 To 2
            a(3 * i + j) = xf(3 * j + i)
        Next j
    Next i
    a(9) = xf(9): a(10) = xf(10): a(11) = xf(11)
    a(12) = 1#
    v = a
    Set MakeXform = swMath.CreateTransform(v)
End Function

Private Function XformCopies(ByVal src As Collection, ByRef xf() As Double) As Collection
    Dim out As Collection, b As Variant, bb As SldWorks.Body2, cP As SldWorks.Body2
    Dim mt As SldWorks.MathTransform
    Set out = New Collection
    Set mt = MakeXform(xf)
    For Each b In src
        Set bb = b
        Set cP = Nothing
        Set cP = bb.Copy
        If Not cP Is Nothing Then
            If Not mt Is Nothing Then cP.ApplyTransform mt
            out.Add cP
        End If
    Next b
    Set XformCopies = out
End Function

' Boolean on fresh copies: Operations2 invalidates both of its inputs,
' and the originals are reused for every candidate and every student.
' ok: 0 = done, 1 = the bodies do not overlap, 2 = the operation failed
Private Function BoolOp(ByVal target As Object, ByVal tool As Object, ByVal op As Long, ByRef ok As Long) As Variant
    Dim bt As SldWorks.Body2, bo As SldWorks.Body2, t1 As SldWorks.Body2, t2 As SldWorks.Body2
    Dim er As Long
    ok = 2
    BoolOp = Empty
    On Error GoTo done
    Set bt = target: Set bo = tool
    Set t1 = bt.Copy
    Set t2 = bo.Copy
    If t1 Is Nothing Or t2 Is Nothing Then
        NoteBoolErr "copy failed"
        Exit Function
    End If
    er = 0
    BoolOp = t1.Operations2(op, t2, er)
    If er <> 0 And er <> BOOLERR_DISJOINT And er <> BOOLERR_NOINTERSECT And er <> BOOLERR_EMPTY Then
        ' Student faces that coincide exactly with the key's can leave a
        ' result touching only along an edge (non-manifold, code 547) -
        ' resetting edge tolerances does not help. Moving the tool one
        ' micron breaks the tie; the hair-thin slivers that leaves are
        ' dropped later by DropSlivers.
        Dim nudge As Long
        For nudge = 1 To 2
            Set t1 = bt.Copy
            Set t2 = bo.Copy
            t2.ApplyTransform NudgeXform(nudge)
            er = 0
            BoolOp = t1.Operations2(op, t2, er)
            If er = 0 Or er = BOOLERR_DISJOINT Or er = BOOLERR_NOINTERSECT Or er = BOOLERR_EMPTY Then Exit For
        Next nudge
    End If
    If er = 0 Then
        ok = 0
    ElseIf er = BOOLERR_DISJOINT Or er = BOOLERR_NOINTERSECT Then
        ok = 1
    ElseIf er = BOOLERR_EMPTY Then
        ' nothing left: an empty intersection, or a cut that removed all
        If op = BOOL_CUT Then ok = 0 Else ok = 1
    Else
        NoteBoolErr CStr(er)
    End If
    Exit Function
done:
    NoteBoolErr "exception " & Err.Number
End Function

' A one-micron shift, in one of two directions.
Private Function NudgeXform(ByVal which As Long) As SldWorks.MathTransform
    Dim xf() As Double
    ReDim xf(0 To 11)
    xf(0) = 1: xf(4) = 1: xf(8) = 1
    If which = 1 Then
        xf(9) = 0.0000006: xf(10) = 0.0000006: xf(11) = 0.0000006
    Else
        xf(9) = -0.0000006: xf(10) = 0.0000006: xf(11) = -0.0000006
    End If
    Set NudgeXform = MakeXform(xf)
End Function

' Distinct swBodyOperationError_e codes seen during one overlay.
Private Sub NoteBoolErr(ByVal code As String)
    If InStr(1, gBoolCodes, "|" & code & "|") = 0 Then gBoolCodes = gBoolCodes & "|" & code & "|"
End Sub

Private Sub AppendResult(ByVal col As Collection, ByVal res As Variant)
    Dim j As Long
    If Not IsArray(res) Then Exit Sub
    For j = LBound(res) To UBound(res)
        If IsObject(res(j)) Then
            If Not res(j) Is Nothing Then col.Add res(j)
        End If
    Next j
End Sub

Private Function IntersectAll(ByVal ca As Collection, ByVal cb As Collection, ByRef nFail As Long) As Collection
    Dim out As Collection, a As Variant, b As Variant, res As Variant, ok As Long
    Set out = New Collection
    For Each a In ca
        For Each b In cb
            res = BoolOp(a, b, BOOL_INTERSECT, ok)
            If ok = 0 Then
                AppendResult out, res
            ElseIf ok = 2 Then
                ' Parasolid sometimes refuses an intersect it will do as
                ' two cuts on messy student geometry: a - (a - b)
                If Not IntersectByCuts(a, b, out) Then nFail = nFail + 1
            End If
        Next b
    Next a
    Set IntersectAll = out
End Function

Private Function IntersectByCuts(ByVal a As Object, ByVal b As Object, ByVal out As Collection) As Boolean
    Dim ca As Collection, cb As Collection, rest As Collection, p As Variant, nF As Long
    IntersectByCuts = False
    Set ca = New Collection: ca.Add a
    Set cb = New Collection: cb.Add b
    nF = 0
    Set rest = SubtractAll(ca, cb, nF)           ' a - b
    If nF > 0 Then Exit Function
    Set rest = SubtractAll(ca, rest, nF)         ' a - (a - b)
    If nF > 0 Then Exit Function
    For Each p In rest
        out.Add p
    Next p
    IntersectByCuts = True
End Function

' Each body of ca, minus every body of cb in turn.
Private Function SubtractAll(ByVal ca As Collection, ByVal cb As Collection, ByRef nFail As Long) As Collection
    Dim out As Collection, pieces As Collection, nxt As Collection
    Dim a As Variant, b As Variant, p As Variant, res As Variant, ok As Long
    Set out = New Collection
    For Each a In ca
        Set pieces = New Collection
        pieces.Add a
        For Each b In cb
            Set nxt = New Collection
            For Each p In pieces
                res = BoolOp(p, b, BOOL_CUT, ok)
                If ok = 0 Then
                    AppendResult nxt, res          ' empty = cut away completely
                ElseIf ok = 1 Then
                    nxt.Add p                      ' tool misses it: keep as is
                Else
                    ' Failed. Keeping the uncut piece would paint all of
                    ' it as missing/extra, so it is left out and counted.
                    nFail = nFail + 1
                End If
            Next p
            Set pieces = nxt
        Next b
        For Each p In pieces
            out.Add p
        Next p
    Next a
    Set SubtractAll = out
End Function

Private Function IntersectVol(ByVal kb As Collection, ByVal sb As Collection, ByRef xf() As Double) As Double
    Dim nFail As Long
    IntersectVol = VolOf(IntersectAll(kb, XformCopies(sb, xf), nFail))
End Function

Private Function VolOf(ByVal col As Collection) As Double
    Dim b As Variant, s As Double
    s = 0
    For Each b In col
        s = s + BodyVol(b)
    Next b
    VolOf = s
End Function

Private Function BodyVol(ByVal b As Object) As Double
    On Error Resume Next
    Dim bb As SldWorks.Body2, mp As Variant
    BodyVol = 0
    Set bb = b
    mp = bb.GetMassProperties(1#)
    If IsArray(mp) Then BodyVol = mp(3)
End Function

' Booleans along coincident faces leave slivers: next to no volume, or
' a few microns thick (2 x volume / area). They only clutter the part.
Private Function DropSlivers(ByVal col As Collection, ByVal minVol As Double) As Collection
    Dim out As Collection, b As Variant, bb As SldWorks.Body2, mp As Variant
    Set out = New Collection
    On Error Resume Next
    For Each b In col
        Set bb = b
        mp = Empty
        mp = bb.GetMassProperties(1#)
        If IsArray(mp) Then
            If mp(3) >= minVol Then
                If mp(4) <= 0 Then
                    out.Add b
                ElseIf 2 * mp(3) / mp(4) >= 0.000005 Then
                    out.Add b
                End If
            End If
        End If
    Next b
    Set DropSlivers = out
End Function

Private Function AlignText(ByRef cr() As Double, ByVal c As Long, ByRef anc() As Long) As String
    If c = 0 And anc(0) = ANC_ORIGIN And anc(1) = ANC_ORIGIN And anc(2) = ANC_ORIGIN Then
        AlignText = "as modeled (origin to origin)"
        Exit Function
    End If
    Dim pos As String
    If anc(0) = anc(1) And anc(1) = anc(2) Then
        pos = "aligned by " & AnchorWord(anc(0))
    Else
        pos = "aligned X: " & AnchorWord(anc(0)) & ", Y: " & AnchorWord(anc(1)) & ", Z: " & AnchorWord(anc(2))
    End If
    AlignText = RotationText(cr, c) & "; " & pos
End Function

Private Function RotationText(ByRef cr() As Double, ByVal c As Long) As String
    Dim cosA As Double, ang As Double, ax(0 To 2) As Double, nrm As Double
    Dim i As Long, k As Long, nm As String
    cosA = (cr(c, 0) + cr(c, 4) + cr(c, 8) - 1) / 2
    ang = ArcCos(cosA) * 180# / PI_C
    If ang < 0.05 Then
        RotationText = "no rotation"
        Exit Function
    End If
    If ang > 179.9 Then
        ' half turn: axis from the diagonal, signs from the off-diagonal
        For i = 0 To 2
            ax(i) = SafeSqr((cr(c, 4 * i) + 1) / 2)
        Next i
        k = 0
        For i = 1 To 2
            If ax(i) > ax(k) Then k = i
        Next i
        For i = 0 To 2
            If i <> k Then
                If cr(c, 3 * k + i) < 0 Then ax(i) = -ax(i)
            End If
        Next i
    Else
        ax(0) = cr(c, 7) - cr(c, 5)
        ax(1) = cr(c, 2) - cr(c, 6)
        ax(2) = cr(c, 3) - cr(c, 1)
    End If
    nrm = SafeSqr(ax(0) * ax(0) + ax(1) * ax(1) + ax(2) * ax(2))
    If nrm > 0 Then
        For i = 0 To 2
            ax(i) = ax(i) / nrm
        Next i
    End If
    nm = ""
    For i = 0 To 2
        If Abs(ax(i)) > 0.999 Then
            nm = Mid$("XYZ", i + 1, 1)
            If ax(i) < 0 Then ang = -ang
        End If
    Next i
    If nm = "" Then nm = "(" & Format$(ax(0), "0.00") & ", " & Format$(ax(1), "0.00") & ", " & Format$(ax(2), "0.00") & ")"
    If Abs(ang - Round(ang)) < 0.05 Then
        RotationText = "rotated " & CStr(Round(ang)) & " deg about " & nm
    Else
        RotationText = "rotated " & Format$(ang, "0.0") & " deg about " & nm
    End If
End Function

Private Function ArcCos(ByVal x As Double) As Double
    If x >= 1 Then
        ArcCos = 0
    ElseIf x <= -1 Then
        ArcCos = PI_C
    ElseIf x = 0 Then
        ArcCos = PI_C / 2                  ' keeps 0 away from Atn
    Else
        ArcCos = Atn(-x / SafeSqr(1 - x * x)) + PI_C / 2
    End If
End Function

' Inside SolidWorks, VBA's Sqr (and ^) intermittently raised Err 5 when
' handed exactly 0 - identical key and student parts produce exact
' zeros. Zero and negative noise never reach Sqr.
Private Function SafeSqr(ByVal x As Double) As Double
    If x <= 0 Then SafeSqr = 0 Else SafeSqr = Sqr(x)
End Function

' The third part: COMMON see-through grey, MISSING (key only) solid
' faculty green, EXTRA (student only) solid student orange, plus hidden
' copies of the full key (green) and the aligned student (orange) for
' reference - Show Body to compare. Returns the image path.
Private Function MakeOverlayPart(ByVal i As Long, ByVal cCom As Collection, ByVal cMis As Collection, _
    ByVal cXtr As Collection, ByVal kRef As Collection, ByVal sRef As Collection) As String
    MakeOverlayPart = ""
    Dim nd As SldWorks.ModelDoc2, pd As SldWorks.PartDoc, tpl As String, ls As Long
    On Error Resume Next
    tpl = swApp.GetUserPreferenceStringValue(TEMPLATE_PART)
    If tpl <> "" Then Set nd = swApp.NewDocument(tpl, 0, 0, 0)
    If nd Is Nothing Then Set nd = swApp.NewPart
    If nd Is Nothing Then
        rErr(i) = rErr(i) & "overlay: could not create a new part; "
        Exit Function
    End If
    Set pd = nd

    AddOverlayBodies pd, cCom, "COMMON", OvlColor(0.72, 0.72, 0.72, 0.75), False
    AddOverlayBodies pd, cMis, "MISSING - key only", OvlColor(KEY_R, KEY_G, KEY_B, 0), False
    AddOverlayBodies pd, cXtr, "EXTRA - student only", OvlColor(STU_R, STU_G, STU_B, 0), False

    ' Screenshot BEFORE the reference bodies exist. On heavy parts a body
    ' that was just hidden can still be on screen when the bitmap is
    ' taken, burying the result under the full green key.
    swApp.ActivateDoc3 nd.GetTitle, False, 0, ls
    nd.ShowNamedView2 "*Isometric", 7
    nd.ViewZoomtofit2
    nd.GraphicsRedraw2

    Dim img As String, prt As String
    img = ShotPath(rPath(i), "OVERLAY_", ".bmp")
    prt = ShotPath(rPath(i), "OVERLAY_", ".SLDPRT")
    If img <> "" Then
        If objFSO.FileExists(img) Then objFSO.DeleteFile img, True
        Err.Clear
        nd.SaveBMP img, IMG_W, IMG_H
        Err.Clear
        If objFSO.FileExists(img) Then
            MakeOverlayPart = img
        Else
            rErr(i) = rErr(i) & "overlay screenshot failed; "
        End If
    End If

    ' full parts, hidden, for reference: Show Body to compare
    AddOverlayBodies pd, kRef, "KEY reference", OvlColor(KEY_R, KEY_G, KEY_B, 0), True
    AddOverlayBodies pd, sRef, "STUDENT aligned", OvlColor(STU_R, STU_G, STU_B, 0), True

    If prt <> "" Then
        If Not SaveCopyAs(nd, prt) Then rErr(i) = rErr(i) & "overlay part not saved: " & prt & "; "
    End If
    swApp.CloseDoc nd.GetTitle
    Err.Clear
End Function

Private Sub AddOverlayBodies(ByVal pd As SldWorks.PartDoc, ByVal col As Collection, ByVal label As String, _
    ByVal clr As Variant, ByVal hideIt As Boolean)
    On Error Resume Next
    Dim b As Variant, bb As SldWorks.Body2, cP As SldWorks.Body2, f As SldWorks.Feature, fb As SldWorks.Body2
    Dim n As Long, nm As String
    n = 0
    For Each b In col
        n = n + 1
        Set bb = b
        Set cP = Nothing: Set f = Nothing
        Set cP = bb.Copy                   ' the collections are reused
        If Not cP Is Nothing Then Set f = pd.CreateFeatureFromBody3(cP, False, 1)
        If f Is Nothing Then
            Set cP = bb.Copy
            If Not cP Is Nothing Then Set f = pd.CreateFeatureFromBody3(cP, False, 0)
        End If
        If Not f Is Nothing Then
            nm = label
            If col.Count > 1 Then nm = nm & " " & n
            f.Name = nm
            f.SetMaterialPropertyValues2 clr, ALL_CONFIGS, Empty
            Set fb = Nothing
            Set fb = FeatureBody(f)
            If Not fb Is Nothing Then
                fb.Name = nm
                fb.MaterialPropertyValues2 = clr
                If hideIt Then fb.HideBody True
            End If
        End If
    Next b
End Sub

Private Function FeatureBody(ByVal f As SldWorks.Feature) As SldWorks.Body2
    On Error Resume Next
    Dim fc As Variant, fa As SldWorks.Face2
    Set FeatureBody = Nothing
    fc = f.GetFaces
    If IsArray(fc) Then
        Set fa = fc(LBound(fc))
        If Not fa Is Nothing Then Set FeatureBody = fa.GetBody
    End If
End Function

' Material property values: RGB, ambient, diffuse, specular,
' shininess, transparency (0 opaque .. 1 clear), emission.
Private Function OvlColor(ByVal r As Double, ByVal g As Double, ByVal b As Double, ByVal transp As Double) As Variant
    Dim v(0 To 8) As Double
    v(0) = r: v(1) = g: v(2) = b
    v(3) = 1#: v(4) = 1#: v(5) = 0.3: v(6) = 0.3: v(7) = transp: v(8) = 0#
    OvlColor = v
End Function

' SaveAs3 is late-bound with a SaveAs fallback for older versions.
' Its return value is unreliable, so the file on disk decides.
Private Function SaveCopyAs(ByVal nd As SldWorks.ModelDoc2, ByVal outPath As String) As Boolean
    On Error Resume Next
    Dim ext As Object, e As Long, w As Long, tries As Long
    SaveCopyAs = False
    If objFSO.FileExists(outPath) Then objFSO.DeleteFile outPath, True
    Set ext = nd.Extension
    For tries = 1 To 2
        Err.Clear
        ext.SaveAs3 outPath, 0, SAVE_SILENT, Nothing, Nothing, e, w
        If Err.Number <> 0 Then
            Err.Clear
            ext.SaveAs outPath, 0, SAVE_SILENT, Nothing, e, w
        End If
        If objFSO.FileExists(outPath) Then
            SaveCopyAs = True
            Exit Function
        End If
    Next tries
End Function

' ===========================================================
' EXCEL OUTPUT
' ===========================================================
Private Sub BuildWorkbook(ByVal root As String)
    Dim xl As Object, wb As Object
    Set xl = CreateObject("Excel.Application")
    xl.ScreenUpdating = False
    xl.DisplayAlerts = False
    Set wb = xl.Workbooks.Add

    BuildResultsSheet wb.Worksheets(1)
    BuildSummarySheet wb
    BuildSketchSheet wb
    If photoMode Then BuildPhotoSheets wb

    On Error Resume Next
    wb.Worksheets(1).Activate
    On Error GoTo 0

    Dim outPath As String
    outPath = root & "\Grading_Results_" & Format$(Now, "yyyy-mm-dd_hhnn") & ".xlsx"
    On Error Resume Next
    wb.SaveAs outPath
    If Err.Number <> 0 Then
        Err.Clear
        xl.ScreenUpdating = True
        xl.DisplayAlerts = True
        xl.Visible = True
        MsgBox "Could not save to:" & vbCrLf & outPath & vbCrLf & "The workbook is open in Excel - save it manually.", vbExclamation
        Exit Sub
    End If
    xl.ScreenUpdating = True
    wb.Close False
    xl.Quit
    Shell "explorer.exe """ & outPath & """", vbNormalFocus
    On Error GoTo 0
End Sub

' Writes one header cell and returns its column number, so optional
' columns can be inserted without renumbering everything after them.
Private Function AddHeader(ByVal ws As Object, ByVal r As Long, ByRef c As Long, ByVal text As String) As Long
    c = c + 1
    ws.Cells(r, c).Value = text
    AddHeader = c
End Function

Private Sub BuildResultsSheet(ByVal ws As Object)
    ws.Name = "Results"
    Dim r As Long, i As Long, c As Long
    r = 1

    ' ---------- KEY PROPERTY BLOCK ----------
    ws.Cells(r, 1).Value = "KEY FILES (reference values)"
    With ws.Range(ws.Cells(r, 1), ws.Cells(r, 6))
        .Merge
        .Font.Bold = True
        .Font.Color = vbWhite
        .Interior.Color = CLR_KEY
    End With
    r = r + 1

    If keyCount = 0 Then
        ws.Cells(r, 1).Value = "No key folder selected - no reference comparison performed."
        ws.Cells(r, 1).Interior.Color = CLR_WARN
        r = r + 2
    Else
        ws.Cells(r, 1).Value = "Key File"
        ws.Cells(r, 2).Value = "Mass (g)"
        ws.Cells(r, 3).Value = "Volume (mm3)"
        ws.Cells(r, 4).Value = "Material"
        ws.Cells(r, 5).Value = "Submissions Matched"
        ws.Cells(r, 6).Value = "Notes / capture diagnostics"
        With ws.Range(ws.Cells(r, 1), ws.Cells(r, 6))
            .Font.Bold = True
            .Interior.Color = CLR_OK
        End With
        r = r + 1
        For i = 0 To keyCount - 1
            ws.Cells(r, 1).Value = kFile(i)
            ws.Cells(r, 2).Value = kMassG(i)
            ws.Cells(r, 3).Value = kVolMM3(i)
            ws.Cells(r, 4).Value = IIf(kMat(i) = "", "(none)", kMat(i))
            ws.Cells(r, 5).Value = CountMatched(i)
            ws.Cells(r, 6).Value = kNote(i)
            ws.Cells(r, 2).NumberFormat = "0.00"
            ws.Cells(r, 3).NumberFormat = "#,##0"
            If kMat(i) = "" Then ws.Cells(r, 4).Interior.Color = CLR_WARN
            r = r + 1
        Next i
        r = r + 1
    End If

    ' ---------- RESULTS TABLE ----------
    Dim cAsn As Long, cStu As Long, cFile As Long, cKey As Long, cMeth As Long, cVer As Long
    Dim cMass As Long, cKMass As Long, cMDev As Long, cVol As Long, cKVol As Long, cVDev As Long
    Dim cOvl As Long, cMis As Long, cXtr As Long, cAli As Long, cMat As Long, cFlg As Long
    Dim cUSk As Long, cUEnt As Long, cUDet As Long, cFxN As Long, cFxDet As Long, cErr As Long
    c = 0
    cAsn = AddHeader(ws, r, c, "Assignment")
    cStu = AddHeader(ws, r, c, "Student")
    cFile = AddHeader(ws, r, c, "File")
    cKey = AddHeader(ws, r, c, "Matched Key")
    cMeth = AddHeader(ws, r, c, "Method")
    cVer = AddHeader(ws, r, c, "Verdict")
    cMass = AddHeader(ws, r, c, "Mass (g)")
    cKMass = AddHeader(ws, r, c, "Key Mass (g)")
    cMDev = AddHeader(ws, r, c, "Mass %Dev")
    cVol = AddHeader(ws, r, c, "Vol (mm3)")
    cKVol = AddHeader(ws, r, c, "Key Vol (mm3)")
    cVDev = AddHeader(ws, r, c, "Vol %Dev")
    If overlayMode Then
        cOvl = AddHeader(ws, r, c, "Shape Overlap %")
        cMis = AddHeader(ws, r, c, "Missing (mm3)")
        cXtr = AddHeader(ws, r, c, "Extra (mm3)")
        cAli = AddHeader(ws, r, c, "Overlay Alignment")
    End If
    cMat = AddHeader(ws, r, c, "Material")
    cFlg = AddHeader(ws, r, c, "Flags")
    cUSk = AddHeader(ws, r, c, "Under-def Sketches")
    cUEnt = AddHeader(ws, r, c, "Under-def Entities")
    cUDet = AddHeader(ws, r, c, "Under-defined (per sketch: under of total)")
    cFxN = AddHeader(ws, r, c, "FIXED Relations")
    cFxDet = AddHeader(ws, r, c, "FIXED (per sketch: entities fixed)")
    cErr = AddHeader(ws, r, c, "Errors")

    Dim hdrRow As Long, lastCol As Long
    hdrRow = r: lastCol = c
    With ws.Range(ws.Cells(r, 1), ws.Cells(r, lastCol))
        .Font.Bold = True
        .Interior.Color = CLR_HDR
    End With
    r = r + 1

    Dim lastStu As String
    lastStu = Chr$(1)
    Dim iR As Long, opened As Boolean
    For iR = 1 To nRec
        If rStu(iR) <> lastStu Then
            lastStu = rStu(iR)
            ws.Cells(r, cAsn).Value = rAsn(iR)
            ws.Cells(r, cStu).Value = IIf(rStu(iR) = "", "(unknown student)", rStu(iR))
            With ws.Range(ws.Cells(r, 1), ws.Cells(r, lastCol))
                .Font.Bold = True
                .Interior.Color = CLR_HDR
            End With
            Dim miss As String
            miss = MissingKeysFor(rStu(iR))
            If miss <> "" Then
                ws.Cells(r, cFlg).Value = "MISSING: " & miss
                ws.Cells(r, cFlg).Interior.Color = CLR_BAD
            End If
            r = r + 1
        End If
        opened = Not (rErr(iR) Like "OPEN FAILED*")
        ws.Cells(r, cAsn).Value = rAsn(iR)
        ws.Cells(r, cStu).Value = rStu(iR)
        ws.Cells(r, cFile).Value = rFile(iR)
        If rKeyIdx(iR) >= 0 Then
            ws.Cells(r, cKey).Value = kFile(rKeyIdx(iR))
            ws.Cells(r, cMeth).Value = rMethod(iR)
            ws.Cells(r, cKMass).Value = kMassG(rKeyIdx(iR))
            ws.Cells(r, cMDev).Value = PctDev(rMassG(iR), kMassG(rKeyIdx(iR)))
            ws.Cells(r, cKVol).Value = kVolMM3(rKeyIdx(iR))
            ws.Cells(r, cVDev).Value = PctDev(rVolMM3(iR), kVolMM3(rKeyIdx(iR)))
        End If
        ws.Cells(r, cVer).Value = rVerdict(iR)
        ws.Cells(r, cMass).Value = rMassG(iR)
        ws.Cells(r, cVol).Value = rVolMM3(iR)
        If overlayMode Then
            If rIoU(iR) >= 0 Then
                ws.Cells(r, cOvl).Value = rIoU(iR)
                ws.Cells(r, cOvl).Interior.Color = OverlapColor(rIoU(iR))
                ws.Cells(r, cMis).Value = rMissMM3(iR)
                ws.Cells(r, cXtr).Value = rExtraMM3(iR)
            End If
            ws.Cells(r, cAli).Value = rAlign(iR)
        End If
        ws.Cells(r, cMat).Value = IIf(Trim$(rMat(iR)) = "", "(none)", rMat(iR))
        ws.Cells(r, cFlg).Value = rFlags(iR)
        If opened Then
            ws.Cells(r, cUSk).Value = rUnderSk(iR)
            ws.Cells(r, cUEnt).Value = rUnderEnt(iR)
            ws.Cells(r, cFxN).Value = rFixedN(iR)
        End If
        ws.Cells(r, cUDet).Value = rUnder(iR)
        ws.Cells(r, cFxDet).Value = rFixed(iR)
        ws.Cells(r, cErr).Value = rErr(iR)

        ws.Cells(r, cVer).Interior.Color = VerdictColor(rVerdict(iR))
        If Trim$(rMat(iR)) = "" Then ws.Cells(r, cMat).Interior.Color = CLR_WARN
        If rFlags(iR) <> "" Then ws.Cells(r, cFlg).Interior.Color = CLR_BAD
        If rUnder(iR) <> "" Then ws.Range(ws.Cells(r, cUSk), ws.Cells(r, cUDet)).Interior.Color = CLR_WARN
        If rFixedN(iR) > 0 Then ws.Range(ws.Cells(r, cFxN), ws.Cells(r, cFxDet)).Interior.Color = CLR_BAD
        r = r + 1
    Next iR

    ws.Range(ws.Cells(hdrRow + 1, cMass), ws.Cells(r, cKMass)).NumberFormat = "0.00"
    ws.Range(ws.Cells(hdrRow + 1, cMDev), ws.Cells(r, cMDev)).NumberFormat = "0.00"
    ws.Range(ws.Cells(hdrRow + 1, cVol), ws.Cells(r, cKVol)).NumberFormat = "#,##0"
    ws.Range(ws.Cells(hdrRow + 1, cVDev), ws.Cells(r, cVDev)).NumberFormat = "0.00"
    If overlayMode Then
        ws.Range(ws.Cells(hdrRow + 1, cOvl), ws.Cells(r, cOvl)).NumberFormat = "0.0"
        ws.Range(ws.Cells(hdrRow + 1, cMis), ws.Cells(r, cXtr)).NumberFormat = "#,##0"
    End If

    On Error Resume Next
    ws.Columns.AutoFit
    ws.Range(ws.Cells(hdrRow + 1, 1), ws.Cells(r, lastCol)).VerticalAlignment = -4160   ' xlTop
    ws.Columns(cFlg).ColumnWidth = 45
    ws.Columns(cUDet).ColumnWidth = 42
    ws.Columns(cFxDet).ColumnWidth = 38
    ws.Columns(cErr).ColumnWidth = 40
    ws.Range(ws.Cells(hdrRow + 1, cFlg), ws.Cells(r, cFlg)).WrapText = True
    ws.Range(ws.Cells(hdrRow + 1, cUDet), ws.Cells(r, cUDet)).WrapText = True
    ws.Range(ws.Cells(hdrRow + 1, cFxDet), ws.Cells(r, cFxDet)).WrapText = True
    ws.Range(ws.Cells(hdrRow + 1, cErr), ws.Cells(r, cErr)).WrapText = True
    ' key-table notes sit above Verdict; let them overflow, not widen it
    ws.Columns(cVer).ColumnWidth = 12
    If overlayMode Then
        ws.Columns(cAli).ColumnWidth = 30
        ws.Range(ws.Cells(hdrRow + 1, cAli), ws.Cells(r, cAli)).WrapText = True
    End If
    ws.Range(ws.Cells(hdrRow + 1, 1), ws.Cells(r, 1)).EntireRow.AutoFit
    On Error GoTo 0
    ' Freeze panes intentionally NOT applied.
End Sub

Private Function VerdictColor(ByVal v As String) As Long
    If v = "MATCH" Then
        VerdictColor = CLR_OK
    ElseIf v = "CHECK" Then
        VerdictColor = CLR_WARN
    ElseIf v <> "" Then
        VerdictColor = CLR_BAD
    Else
        VerdictColor = xlNoFillConst()
    End If
End Function

Private Function OverlapColor(ByVal pct As Double) As Long
    If pct >= OVL_OK_PCT Then
        OverlapColor = CLR_OK
    ElseIf pct >= OVL_CHECK_PCT Then
        OverlapColor = CLR_WARN
    Else
        OverlapColor = CLR_BAD
    End If
End Function

Private Function xlNoFillConst() As Long
    xlNoFillConst = 16777215        ' white
End Function

Private Function CountMatched(ByVal k As Long) As Long
    Dim i As Long, n As Long
    n = 0
    For i = 1 To nRec
        If rKeyIdx(i) = k Then n = n + 1
    Next i
    CountMatched = n
End Function

Private Function MissingKeysFor(ByVal stu As String) As String
    MissingKeysFor = ""
    If keyCount = 0 Or stu = "" Then Exit Function
    Dim k As Long, i As Long, out As String
    out = ""
    For k = 0 To keyCount - 1
        Dim found As Boolean
        found = False
        For i = 1 To nRec
            If rStu(i) = stu And rKeyIdx(i) = k Then found = True: Exit For
        Next i
        If Not found Then out = out & kFile(k) & ", "
    Next k
    If out <> "" Then MissingKeysFor = Left$(out, Len(out) - 2)
End Function

Private Sub BuildSummarySheet(ByVal wb As Object)
    Dim ws As Object
    Set ws = wb.Worksheets.Add(, wb.Worksheets(wb.Worksheets.Count))
    ws.Name = "Summary"

    Dim c As Long
    Dim sAsn As Long, sStu As Long, sFiles As Long, sMatch As Long, sCheck As Long, sMis As Long
    Dim sNoKey As Long, sFxF As Long, sFxN As Long, sUdF As Long, sUdE As Long, sOvl As Long
    Dim sMiss As Long, sFlg As Long
    c = 0
    sAsn = AddHeader(ws, 1, c, "Assignment")
    sStu = AddHeader(ws, 1, c, "Student")
    sFiles = AddHeader(ws, 1, c, "Files")
    sMatch = AddHeader(ws, 1, c, "MATCH")
    sCheck = AddHeader(ws, 1, c, "CHECK")
    sMis = AddHeader(ws, 1, c, "MISMATCH")
    sNoKey = AddHeader(ws, 1, c, "No Key")
    sFxF = AddHeader(ws, 1, c, "Fixed-Relation Files")
    sFxN = AddHeader(ws, 1, c, "FIXED Relations")
    sUdF = AddHeader(ws, 1, c, "Underdefined Files")
    sUdE = AddHeader(ws, 1, c, "Under-def Entities")
    If overlayMode Then sOvl = AddHeader(ws, 1, c, "Lowest Shape Overlap %")
    sMiss = AddHeader(ws, 1, c, "Missing Submissions")
    sFlg = AddHeader(ws, 1, c, "Flags")
    With ws.Range(ws.Cells(1, 1), ws.Cells(1, c))
        .Font.Bold = True
        .Interior.Color = CLR_HDR
    End With

    Dim r As Long
    r = 2
    Dim done As String
    done = ""
    Dim i As Long, j As Long
    For i = 1 To nRec
        If rStu(i) <> "" And InStr(done, "|" & rStu(i) & "|") = 0 Then
            done = done & "|" & rStu(i) & "|"
            Dim nFiles As Long, nm As Long, nC As Long, nX As Long, nN As Long, nFx As Long, nUd As Long
            Dim nFxRel As Long, nUdEnt As Long, minOvl As Double
            Dim flg As String
            nFiles = 0: nm = 0: nC = 0: nX = 0: nN = 0: nFx = 0: nUd = 0: flg = ""
            nFxRel = 0: nUdEnt = 0: minOvl = -1
            For j = 1 To nRec
                If rStu(j) = rStu(i) Then
                    nFiles = nFiles + 1
                    If rVerdict(j) = "MATCH" Then nm = nm + 1
                    If rVerdict(j) = "CHECK" Then nC = nC + 1
                    If rVerdict(j) = "MISMATCH" Then nX = nX + 1
                    If rVerdict(j) = "NO KEY" Then nN = nN + 1
                    If rFixedN(j) > 0 Then nFx = nFx + 1
                    If rUnderSk(j) > 0 Then nUd = nUd + 1
                    nFxRel = nFxRel + rFixedN(j)
                    nUdEnt = nUdEnt + rUnderEnt(j)
                    If rIoU(j) >= 0 Then
                        If minOvl < 0 Or rIoU(j) < minOvl Then minOvl = rIoU(j)
                    End If
                    If rFlags(j) <> "" Then flg = flg & rFile(j) & ": " & rFlags(j)
                End If
            Next j
            ws.Cells(r, sAsn).Value = rAsn(i)
            ws.Cells(r, sStu).Value = rStu(i)
            ws.Cells(r, sFiles).Value = nFiles
            ws.Cells(r, sMatch).Value = nm
            ws.Cells(r, sCheck).Value = nC
            ws.Cells(r, sMis).Value = nX
            ws.Cells(r, sNoKey).Value = nN
            ws.Cells(r, sFxF).Value = nFx
            ws.Cells(r, sFxN).Value = nFxRel
            ws.Cells(r, sUdF).Value = nUd
            ws.Cells(r, sUdE).Value = nUdEnt
            ws.Cells(r, sMiss).Value = MissingKeysFor(rStu(i))
            ws.Cells(r, sFlg).Value = flg
            If nm = nFiles And nFiles > 0 Then ws.Cells(r, sMatch).Interior.Color = CLR_OK
            If nC > 0 Then ws.Cells(r, sCheck).Interior.Color = CLR_WARN
            If nX > 0 Then ws.Cells(r, sMis).Interior.Color = CLR_BAD
            If nFx > 0 Then ws.Range(ws.Cells(r, sFxF), ws.Cells(r, sFxN)).Interior.Color = CLR_BAD
            If nUd > 0 Then ws.Range(ws.Cells(r, sUdF), ws.Cells(r, sUdE)).Interior.Color = CLR_WARN
            If overlayMode Then
                If minOvl >= 0 Then
                    ws.Cells(r, sOvl).Value = minOvl
                    ws.Cells(r, sOvl).NumberFormat = "0.0"
                    ws.Cells(r, sOvl).Interior.Color = OverlapColor(minOvl)
                End If
            End If
            If flg <> "" Then ws.Cells(r, sFlg).Interior.Color = CLR_BAD
            If ws.Cells(r, sMiss).Value <> "" Then ws.Cells(r, sMiss).Interior.Color = CLR_WARN
            r = r + 1
        End If
    Next i
    On Error Resume Next
    ws.Columns.AutoFit
    ws.Columns(sFlg).ColumnWidth = 60
    On Error GoTo 0
End Sub

' One row per sketch that is under-defined, over-defined, unsolved
' or held by Fix relations. AutoFilter makes it easy to slice.
Private Sub BuildSketchSheet(ByVal wb As Object)
    Dim ws As Object
    Set ws = wb.Worksheets.Add(, wb.Worksheets(wb.Worksheets.Count))
    ws.Name = "Sketch Detail"

    Dim c As Long
    Dim dAsn As Long, dStu As Long, dFile As Long, dSk As Long, dSt As Long
    Dim dUnd As Long, dTot As Long, dBrk As Long, dFx As Long, dFxE As Long
    c = 0
    dAsn = AddHeader(ws, 1, c, "Assignment")
    dStu = AddHeader(ws, 1, c, "Student")
    dFile = AddHeader(ws, 1, c, "File")
    dSk = AddHeader(ws, 1, c, "Sketch")
    dSt = AddHeader(ws, 1, c, "Sketch Status")
    dUnd = AddHeader(ws, 1, c, "Under-def Entities")
    dTot = AddHeader(ws, 1, c, "Total Entities")
    dBrk = AddHeader(ws, 1, c, "Under-defined Breakdown")
    dFx = AddHeader(ws, 1, c, "FIXED Relations")
    dFxE = AddHeader(ws, 1, c, "Entities with Fix")
    With ws.Range(ws.Cells(1, 1), ws.Cells(1, c))
        .Font.Bold = True
        .Interior.Color = CLR_HDR
    End With

    If nSd = 0 Then
        ws.Cells(2, 1).Value = "Every student sketch is fully defined without Fix relations."
        ws.Cells(2, 1).Interior.Color = CLR_OK
        On Error Resume Next
        ws.Columns.AutoFit
        On Error GoTo 0
        Exit Sub
    End If

    Dim s As Long, i As Long, r As Long
    r = 2
    For s = 1 To nSd
        i = sdRec(s)
        ws.Cells(r, dAsn).Value = rAsn(i)
        ws.Cells(r, dStu).Value = rStu(i)
        ws.Cells(r, dFile).Value = rFile(i)
        ws.Cells(r, dSk).Value = sdSketch(s)
        ws.Cells(r, dSt).Value = sdStatus(s)
        ws.Cells(r, dUnd).Value = sdUnder(s)
        ws.Cells(r, dTot).Value = sdTotal(s)
        ws.Cells(r, dBrk).Value = sdBreak(s)
        ws.Cells(r, dFx).Value = sdFixed(s)
        ws.Cells(r, dFxE).Value = sdFixEnt(s)
        If sdUnder(s) > 0 Then ws.Range(ws.Cells(r, dUnd), ws.Cells(r, dBrk)).Interior.Color = CLR_WARN
        If sdFixed(s) > 0 Then ws.Range(ws.Cells(r, dFx), ws.Cells(r, dFxE)).Interior.Color = CLR_BAD
        If sdStatus(s) = "over-defined" Or sdStatus(s) = "no solution" Or sdStatus(s) = "invalid solution" Then
            ws.Cells(r, dSt).Interior.Color = CLR_BAD
        ElseIf sdFixed(s) > 0 Then
            ws.Cells(r, dSt).Interior.Color = CLR_BAD
        ElseIf sdStatus(s) = "under-defined" Then
            ws.Cells(r, dSt).Interior.Color = CLR_WARN
        End If
        r = r + 1
    Next s

    On Error Resume Next
    ws.Range(ws.Cells(1, 1), ws.Cells(r - 1, c)).AutoFilter
    ws.Columns.AutoFit
    On Error GoTo 0
End Sub

' ===========================================================
' PER-STUDENT COMPARISON SHEETS
' Layout per file block:
'   banner : file name + verdict
'   labels : KEY | STUDENT | OVERLAY (mode 3), one column each
'   images : 8 rows x 18pt = 2 inches, each anchored in its column
'   property table to the right of the images
'   legend (mode 3) and an issues line below
' ===========================================================
Private Sub BuildPhotoSheets(ByVal wb As Object)
    Dim usedNames As String
    usedNames = ""
    Dim done As String
    done = ""
    Dim i As Long, j As Long

    ' column layout: A gutter, one column per image, then properties
    Dim cKI As Long, cSI As Long, cOI As Long, cP As Long, cLast As Long
    cKI = 2: cSI = 3
    If overlayMode Then
        cOI = 4: cP = 5
    Else
        cOI = 0: cP = 4
    End If
    cLast = cP + 3

    For i = 1 To nRec
        If rStu(i) <> "" And InStr(done, "|" & rStu(i) & "|") = 0 Then
            done = done & "|" & rStu(i) & "|"
            Dim ws As Object
            Set ws = wb.Worksheets.Add(, wb.Worksheets(wb.Worksheets.Count))

            Dim nm As String, tryNm As String, sfx As Long
            nm = SafeSheet(rStu(i))
            tryNm = nm: sfx = 1
            Do While InStr(usedNames, "|" & tryNm & "|") > 0
                sfx = sfx + 1
                tryNm = Left$(nm, 24) & " (" & sfx & ")"
            Loop
            usedNames = usedNames & "|" & tryNm & "|"
            On Error Resume Next
            ws.Name = tryNm
            On Error GoTo 0

            ws.Columns(1).ColumnWidth = 2
            ws.Columns(cKI).ColumnWidth = IMG_COLW
            ws.Columns(cSI).ColumnWidth = IMG_COLW
            If overlayMode Then ws.Columns(cOI).ColumnWidth = IMG_COLW
            ws.Columns(cP).ColumnWidth = 20
            ws.Columns(cP + 1).ColumnWidth = 14
            ws.Columns(cP + 2).ColumnWidth = 14
            ws.Columns(cP + 3).ColumnWidth = 10

            Dim r As Long
            r = 1
            ws.Cells(r, 1).Value = rStu(i) & "   -   " & rAsn(i)
            With ws.Range(ws.Cells(r, 1), ws.Cells(r, cLast))
                .Merge
                .Font.Bold = True
                .Font.Size = 14
                .Interior.Color = CLR_HDR
            End With
            r = r + 2

            For j = 1 To nRec
                If rStu(j) = rStu(i) Then
                    ' ---- file banner ----
                    ws.Cells(r, 1).Value = rFile(j) & "     [ " & rVerdict(j) & " ]"
                    With ws.Range(ws.Cells(r, 1), ws.Cells(r, cLast))
                        .Merge
                        .Font.Bold = True
                        .Interior.Color = VerdictColor(rVerdict(j))
                    End With
                    r = r + 1

                    ' ---- column labels ----
                    ' Do NOT use IIf here: it is a function, so VBA evaluates
                    ' BOTH branches and kFile(-1) throws on unmatched files.
                    ws.Cells(r, cKI).Value = "KEY (reference): " & KeyNameFor(rKeyIdx(j))
                    With ws.Cells(r, cKI)
                        .Font.Bold = True
                        .Font.Color = vbWhite
                        .Interior.Color = CLR_KEY
                    End With
                    ws.Cells(r, cSI).Value = "STUDENT: " & rFile(j)
                    With ws.Cells(r, cSI)
                        .Font.Bold = True
                        .Font.Color = vbWhite
                        .Interior.Color = CLR_STU
                    End With
                    If overlayMode Then
                        ws.Cells(r, cOI).Value = "OVERLAY: student moved onto key"
                        With ws.Cells(r, cOI)
                            .Font.Bold = True
                            .Interior.Color = CLR_HDR
                        End With
                    End If
                    r = r + 1

                    ' ---- image band: 8 rows x 18pt = 144pt = 2 inches ----
                    Dim imgRow As Long, rr As Long
                    imgRow = r
                    For rr = imgRow To imgRow + 7
                        ws.Rows(rr).RowHeight = 18
                    Next rr

                    On Error Resume Next
                    If rKeyIdx(j) >= 0 Then
                        If kImg(rKeyIdx(j)) <> "" Then
                            If objFSO.FileExists(kImg(rKeyIdx(j))) Then
                                ws.Shapes.AddPicture kImg(rKeyIdx(j)), False, True, _
                                    ws.Cells(imgRow, cKI).Left + 2, ws.Cells(imgRow, cKI).Top, IMG_WIDE, IMG_PTS
                            End If
                        End If
                    End If
                    If rImg(j) <> "" Then
                        If objFSO.FileExists(rImg(j)) Then
                            ws.Shapes.AddPicture rImg(j), False, True, _
                                ws.Cells(imgRow, cSI).Left + 2, ws.Cells(imgRow, cSI).Top, IMG_WIDE, IMG_PTS
                        End If
                    End If
                    If overlayMode Then
                        If rOvlImg(j) <> "" Then
                            If objFSO.FileExists(rOvlImg(j)) Then
                                ws.Shapes.AddPicture rOvlImg(j), False, True, _
                                    ws.Cells(imgRow, cOI).Left + 2, ws.Cells(imgRow, cOI).Top, IMG_WIDE, IMG_PTS
                            End If
                        End If
                    End If
                    On Error GoTo 0

                    ' ---- property comparison beside the images ----
                    ws.Cells(imgRow, cP).Value = "Property"
                    ws.Cells(imgRow, cP + 1).Value = "Key"
                    ws.Cells(imgRow, cP + 2).Value = "Student"
                    ws.Cells(imgRow, cP + 3).Value = "%Dev"
                    With ws.Range(ws.Cells(imgRow, cP), ws.Cells(imgRow, cP + 3))
                        .Font.Bold = True
                        .Interior.Color = CLR_HDR
                    End With
                    ws.Cells(imgRow + 1, cP).Value = "Mass (g)"
                    ws.Cells(imgRow + 2, cP).Value = "Volume (mm3)"
                    ws.Cells(imgRow + 3, cP).Value = "Material"
                    ws.Range(ws.Cells(imgRow + 1, cP), ws.Cells(imgRow + 3, cP)).Font.Bold = True
                    ws.Range(ws.Cells(imgRow + 1, cP + 1), ws.Cells(imgRow + 3, cP + 1)).Interior.Color = CLR_KEY
                    ws.Range(ws.Cells(imgRow + 1, cP + 1), ws.Cells(imgRow + 3, cP + 1)).Font.Color = vbWhite

                    Dim dm2 As Double, dv2 As Double
                    dm2 = 0: dv2 = 0
                    If rKeyIdx(j) >= 0 Then
                        ws.Cells(imgRow + 1, cP + 1).Value = kMassG(rKeyIdx(j))
                        ws.Cells(imgRow + 2, cP + 1).Value = kVolMM3(rKeyIdx(j))
                        ws.Cells(imgRow + 3, cP + 1).Value = IIf(kMat(rKeyIdx(j)) = "", "(none)", kMat(rKeyIdx(j)))
                        dm2 = PctDev(rMassG(j), kMassG(rKeyIdx(j)))
                        dv2 = PctDev(rVolMM3(j), kVolMM3(rKeyIdx(j)))
                        ws.Cells(imgRow + 1, cP + 3).Value = dm2
                        ws.Cells(imgRow + 2, cP + 3).Value = dv2
                        ws.Cells(imgRow + 1, cP + 3).Interior.Color = DevColor(dm2)
                        ws.Cells(imgRow + 2, cP + 3).Interior.Color = DevColor(dv2)
                        ws.Cells(imgRow + 1, cP + 2).Interior.Color = DevColor(dm2)
                        ws.Cells(imgRow + 2, cP + 2).Interior.Color = DevColor(dv2)
                    End If
                    ws.Cells(imgRow + 1, cP + 2).Value = rMassG(j)
                    ws.Cells(imgRow + 2, cP + 2).Value = rVolMM3(j)
                    ws.Cells(imgRow + 3, cP + 2).Value = IIf(rMat(j) = "", "(none)", rMat(j))

                    ' material cell coloring
                    If Trim$(rMat(j)) = "" Then
                        ws.Cells(imgRow + 3, cP + 2).Interior.Color = CLR_WARN
                    ElseIf rKeyIdx(j) >= 0 Then
                        If LCase$(Trim$(rMat(j))) = LCase$(Trim$(kMat(rKeyIdx(j)))) Then
                            ws.Cells(imgRow + 3, cP + 2).Interior.Color = CLR_OK
                        Else
                            ws.Cells(imgRow + 3, cP + 2).Interior.Color = CLR_BAD
                        End If
                    End If

                    ws.Cells(imgRow + 1, cP + 1).NumberFormat = "0.00"
                    ws.Cells(imgRow + 1, cP + 2).NumberFormat = "0.00"
                    ws.Cells(imgRow + 2, cP + 1).NumberFormat = "#,##0"
                    ws.Cells(imgRow + 2, cP + 2).NumberFormat = "#,##0"
                    ws.Cells(imgRow + 1, cP + 3).NumberFormat = "0.00"
                    ws.Cells(imgRow + 2, cP + 3).NumberFormat = "0.00"

                    ' ---- overlay results ----
                    If overlayMode Then
                        ws.Cells(imgRow + 4, cP).Value = "Shape overlap %"
                        ws.Cells(imgRow + 5, cP).Value = "Missing (mm3)"
                        ws.Cells(imgRow + 6, cP).Value = "Extra (mm3)"
                        ws.Cells(imgRow + 7, cP).Value = "Alignment"
                        ws.Range(ws.Cells(imgRow + 4, cP), ws.Cells(imgRow + 7, cP)).Font.Bold = True
                        If rIoU(j) >= 0 Then
                            ws.Cells(imgRow + 4, cP + 2).Value = rIoU(j)
                            ws.Cells(imgRow + 4, cP + 2).NumberFormat = "0.0"
                            ws.Cells(imgRow + 4, cP + 2).Interior.Color = OverlapColor(rIoU(j))
                            ws.Cells(imgRow + 5, cP + 2).Value = rMissMM3(j)
                            ws.Cells(imgRow + 6, cP + 2).Value = rExtraMM3(j)
                            ws.Range(ws.Cells(imgRow + 5, cP + 2), ws.Cells(imgRow + 6, cP + 2)).NumberFormat = "#,##0"
                            If rMissMM3(j) > 0.005 * kVolMM3(rKeyIdx(j)) Then ws.Cells(imgRow + 5, cP + 2).Interior.Color = CLR_BAD
                            If rExtraMM3(j) > 0.005 * kVolMM3(rKeyIdx(j)) Then ws.Cells(imgRow + 6, cP + 2).Interior.Color = CLR_BAD
                        End If
                        ws.Cells(imgRow + 7, cP + 1).Value = rAlign(j)
                        With ws.Range(ws.Cells(imgRow + 7, cP + 1), ws.Cells(imgRow + 7, cP + 3))
                            .Merge
                            .Font.Size = 8
                            .WrapText = True
                        End With
                    End If

                    r = imgRow + 8

                    If overlayMode Then
                        ws.Cells(r, cOI).Value = "grey see-through = same as key   green = key only (missing)   orange = student only (extra)"
                        ws.Cells(r, cOI).Font.Size = 8
                        r = r + 1
                    End If

                    ' ---- issues line, full width ----
                    Dim iss As String, nLines As Long
                    iss = ""
                    If rFlags(j) <> "" Then iss = "Flags: " & rFlags(j)
                    If rUnder(j) <> "" Then AddLine iss, "Under-defined: " & Replace(rUnder(j), vbLf, ";  ")
                    If rFixed(j) <> "" Then AddLine iss, "FIXED relations: " & Replace(rFixed(j), vbLf, ";  ")
                    If iss <> "" Then
                        nLines = Len(iss) - Len(Replace(iss, vbLf, "")) + 1
                        ws.Cells(r, 1).Value = iss
                        With ws.Range(ws.Cells(r, 1), ws.Cells(r, cLast))
                            .Merge
                            .Interior.Color = CLR_WARN
                            .WrapText = True
                            .VerticalAlignment = -4160
                        End With
                        ws.Rows(r).RowHeight = 15 * nLines + 3
                        r = r + 1
                    End If

                    r = r + 1
                End If
            Next j
        End If
    Next i
End Sub

' Bounds-safe key file name. Returns a placeholder rather than
' throwing when the record has no matched key (index -1).
Private Function KeyNameFor(ByVal idx As Long) As String
    If idx < 0 Or idx >= keyCount Then
        KeyNameFor = "(no key matched)"
    Else
        KeyNameFor = kFile(idx)
    End If
End Function

Private Function DevColor(ByVal d As Double) As Long
    If d <= MATCH_TOL_PCT Then
        DevColor = CLR_OK
    ElseIf d <= CHECK_TOL_PCT Then
        DevColor = CLR_WARN
    Else
        DevColor = CLR_BAD
    End If
End Function

Private Function SafeSheet(ByVal s As String) As String
    Dim bad As Variant, b As Variant
    bad = Array("\", "/", ":", "*", "?", "[", "]")
    For Each b In bad
        s = Replace(s, b, " ")
    Next b
    If Len(s) > 28 Then s = Left$(s, 28)
    SafeSheet = Trim$(s)
End Function

' ===========================================================
' FAILURE REPORT + CLIPBOARD HANDOFF
' ===========================================================
Private Sub ReportFailure(ByVal stage As String, ByVal errNum As Long, ByVal errDesc As String)
    On Error Resume Next
    Dim d As String
    d = "SolidWorks Grading Macro v7 - failure report" & vbCrLf & _
        "-------------------------------------------" & vbCrLf & _
        "Stage           : " & stage & vbCrLf & _
        "Error number    : " & errNum & vbCrLf & _
        "Error text      : " & errDesc & vbCrLf & _
        "Last file seen  : " & gLastFile & vbCrLf & _
        "Key paths found : " & nKeyPath & vbCrLf & _
        "Stu paths found : " & nStuPath & vbCrLf & _
        "Files processed : " & nRec & vbCrLf & _
        "Keys loaded     : " & keyCount & vbCrLf & _
        "Photo mode      : " & photoMode & vbCrLf & _
        "Overlay mode    : " & overlayMode & vbCrLf & _
        "SW version      : " & swApp.RevisionNumber & vbCrLf & _
        "Timestamp       : " & Format$(Now, "yyyy-mm-dd hh:nn:ss") & vbCrLf & vbCrLf & _
        "Ask the assistant:" & vbCrLf & _
        "The SolidWorks VBA grading macro failed with the details above. " & _
        "Identify the root cause in the named stage and give me a corrected " & _
        "version of only the affected procedure. Known VBA traps in this " & _
        "code base: And/Or do not short-circuit; IIf is a function so both " & _
        "branches always evaluate; reserved words such as Enum cannot be " & _
        "variable names; early-bound calls to missing API members are " & _
        "compile errors rather than trappable ones."

    Dim msg As String
    msg = "Error during [" & stage & "]" & vbCrLf & vbCrLf & _
          "Err " & errNum & ": " & errDesc & vbCrLf & _
          "Last file: " & gLastFile & vbCrLf & vbCrLf & _
          "Copy full diagnostic details to the clipboard for AI troubleshooting?"

    If MsgBox(msg, vbYesNo + vbCritical, "Grading macro failed") = vbYes Then
        If CopyTextToClipboard(d) Then
            MsgBox "Diagnostics copied. Paste into your AI assistant.", vbInformation
        Else
            MsgBox d, vbInformation, "Copy this text manually"
        End If
    End If
End Sub

Private Function CopyTextToClipboard(ByVal txt As String) As Boolean
    On Error GoTo Fail
    Dim tmp As String, ts As Object
    tmp = objFSO.GetSpecialFolder(2).Path & "\swgrade_diag.txt"
    Set ts = objFSO.CreateTextFile(tmp, True)
    ts.Write txt
    ts.Close
    Shell "cmd /c clip < """ & tmp & """", vbHide
    CopyTextToClipboard = True
    Exit Function
Fail:
    CopyTextToClipboard = False
End Function

' ===========================================================
Private Function BrowseForFolder(msg As String) As String
    Dim sh As Object, folder As Object
    Set sh = CreateObject("Shell.Application")
    Set folder = sh.BrowseForFolder(0, msg, &H1, 0)
    If Not folder Is Nothing Then BrowseForFolder = folder.Self.Path Else BrowseForFolder = ""
End Function


