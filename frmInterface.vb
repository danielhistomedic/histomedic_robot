Imports System.Drawing.Printing
Imports System.IO
Imports System.Text
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Net
Imports System.Xml
Imports Newtonsoft.Json

Public Class frmInterface

    Private Const FTP_Remoto_Host As String = "ftp://histomedic.mx"
    Private Const FTP_Remoto_Usuario As String = "ftp_admin@histomedic.mx"
    Private Const FTP_Remoto_Password As String = "Jhytmd2cKb*5"

    Public cnn_MySQL_Admin As New MySqlConnector.MySqlConnection
    Public cnn_MySQL_Central As New MySqlConnector.MySqlConnection
    Public cnn_MySQL_Local As New MySqlConnector.MySqlConnection
    Public cnn_MySQL_CentralAsync As New MySqlConnector.MySqlConnection
    Public cnn_MySQL_LocalAsync As New MySqlConnector.MySqlConnection

    Public cnn_MySQL_CentralAsyncALM As New MySqlConnector.MySqlConnection
    Public cnn_MySQL_LocalAsyncALM As New MySqlConnector.MySqlConnection

    Dim tb_sucursales_plat As DataTable

    Dim PorcDescAplicado As String = ""
    Dim PrecioPublico As Double = 0

    Dim AlmacenBase As String = ""
    Dim SucursalId As Integer = 0
    Public CLUES As String = ""
    Dim cadena As String = ""
    'Dim IdCaja As Integer = 0
    Dim cSiglas As String = ""

    Dim pbMaterial As New PictureBox
    Dim pbLienzoPromo As New PictureBox
    Dim pbLienzoRemate As New PictureBox
    Dim pbLienzoDirecto As New PictureBox

    Dim Impresora As String = ""
    Dim version As Integer = 0

    Dim tb_ClienteData As DataTable
    Dim IpServidor As String = ""

    Private cts As CancellationTokenSource
    Private export_hosting_tarea As Task
    Private ReadOnly cancelarCargaEstudios As New CancellationTokenSource()
    Private cargaEstudiosTarea As Task
    Private cadenaLocalEstudios As String = ""

    ' El coordinador toma un solo canal a la vez. Las operaciones nunca toman el bloqueo global.
    Private ReadOnly bloqueoConexionCentral As New Object()
    Private ReadOnly bloqueoCirugias As New Object()
    ' Un alta local ya realizada no debe repetirse si falta el acuse de paciente en esta sesión.
    Private ReadOnly pacientesPorVincular As New Dictionary(Of Integer, Integer)()
    Private ReadOnly bloqueoProcesoSP As New Object()
    Private limiteRegistrosExportacion As Integer = 2000
    Private ReadOnly ultimoIdDescargaPortal As New Dictionary(Of String, Long)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly borradosSinGuidAvisados As New HashSet(Of String)(StringComparer.Ordinal)
    Private estadoConexionCentral As Integer = 0
    Private comprobacionCentralActiva As Integer = 0
    Private robotActivo As Integer = 0
    Private cerrandoRobot As Integer = 0
    Private intentosReconexionCentral As Integer = 0
    Private proximaComprobacionCentralTicks As Long = 0
    Private WithEvents TimerReconexionCentral As New System.Timers.Timer(5000)
    Private WithEvents TimerCamas As New System.Windows.Forms.Timer() With {.Interval = 300000}

#Region "Propiedades"

    Protected str_FTP_USUARIO As String
    Public Property FTP_USUARIO() As String
        Get
            Return str_FTP_USUARIO
        End Get
        Set(ByVal Value As String)
            str_FTP_USUARIO = Value
        End Set
    End Property

    Protected str_FTP_PASSWORD As String
    Public Property FTP_PASSWORD() As String
        Get
            Return str_FTP_PASSWORD
        End Get
        Set(ByVal Value As String)
            str_FTP_PASSWORD = Value
        End Set
    End Property

    Protected str_FTP_IP As String
    Public Property FTP_IP() As String
        Get
            Return str_FTP_IP
        End Get
        Set(ByVal Value As String)
            str_FTP_IP = Value
        End Set
    End Property


#End Region

#Region "Funciones"

    Private Function HabilitarEstatusConexionCentral(ByVal valor As Boolean)

        If Me.IsDisposed OrElse Me.Disposing OrElse Not Me.IsHandleCreated Then Return Nothing
        If Me.InvokeRequired Then
            Me.BeginInvoke(New Action(Of Boolean)(Sub(estado) HabilitarEstatusConexionCentral(estado)), valor)
            Return Nothing
        End If

        If valor Then
            Me.btnConectarDBCentral.TextColor = Color.Green
        Else
            Me.btnConectarDBCentral.TextColor = Color.Crimson
        End If

    End Function

    Private ReadOnly Property CentralDisponible As Boolean
        Get
            Return Interlocked.CompareExchange(estadoConexionCentral, 0, 0) = 1
        End Get
    End Property

    Private Shared Function EsperaReconexionCentral(ByVal intentos As Integer) As Integer
        Select Case intentos
            Case 0 : Return 20000
            Case 1 : Return 60000
            Case 2 : Return 180000
            Case Else : Return 300000
        End Select
    End Function

    Private Shared Function EsFalloDeTransporte(ByVal fallo As Exception, ByVal canal As MySqlConnector.MySqlConnection) As Boolean
        If canal Is Nothing OrElse canal.State <> ConnectionState.Open Then Return True
        Dim causa As Exception = fallo
        While causa IsNot Nothing
            If TypeOf causa Is System.Net.Sockets.SocketException OrElse TypeOf causa Is IOException OrElse TypeOf causa Is TimeoutException Then Return True
            If TypeOf causa Is MySqlConnector.MySqlException Then
                Select Case DirectCast(causa, MySqlConnector.MySqlException).Number
                    Case 1042, 2002, 2003, 2006, 2013 : Return True
                End Select
            End If
            causa = causa.InnerException
        End While
        Return False
    End Function

    Private ReadOnly bloqueoPrincipal As New Object()
    Private ReadOnly bloqueoGeneral As New Object()
    Private ReadOnly bloqueoAlmacen As New Object()
    Private ReadOnly bloqueoAdmin As New Object()

    Private Function BloqueoCanal(canal As MySqlConnector.MySqlConnection) As Object
        If canal Is cx_MySQL_CentralAsyncALM Then Return bloqueoAlmacen
        If canal Is cx_MySQL_CentralAsync Then Return bloqueoGeneral
        If canal Is cx_MySQL_Admin Then Return bloqueoAdmin
        Return bloqueoPrincipal
    End Function
    Private ReadOnly actividadCentral As New System.Collections.Concurrent.ConcurrentDictionary(Of MySqlConnector.MySqlConnection, DateTime)
    Private ReadOnly pruebasPendientes As New System.Collections.Concurrent.ConcurrentDictionary(Of MySqlConnector.MySqlConnection, Object)

    Private Sub RegistrarActividadCentral(canal As MySqlConnector.MySqlConnection)
        actividadCentral(canal) = DateTime.UtcNow
        pruebasPendientes.TryRemove(canal, Nothing)
    End Sub

    Private Sub RegistrarErrorCentral(ByVal fallo As Exception, ByVal canal As MySqlConnector.MySqlConnection, ByVal operacion As String,
                                      Optional reloj As System.Diagnostics.Stopwatch = Nothing, Optional confirmacion As Boolean = False)
        Dim mysql = TryCast(fallo, MySqlConnector.MySqlException)
        Dim nombre = If(canal Is cx_MySQL_CentralAsyncALM, "Almacén", If(canal Is cx_MySQL_CentralAsync, "General",
                     If(canal Is cx_MySQL_Admin, "Admin", "Principal")))
        Dim codigo As String = fallo.GetType().Name
        If mysql IsNot Nothing Then codigo &= " MySQL=" & mysql.Number.ToString() & " " & mysql.ErrorCode.ToString()
        If reloj IsNot Nothing Then codigo &= " " & reloj.ElapsedMilliseconds.ToString() & " ms"
        Dim causa = fallo.GetBaseException()
        If causa IsNot fallo Then codigo &= " causa=" & causa.GetType().Name
        If TypeOf causa Is System.Net.Sockets.SocketException Then codigo &= " " & DirectCast(causa, System.Net.Sockets.SocketException).SocketErrorCode.ToString()
        ' No incluir SQL, valores, credenciales ni mensajes del servidor.
        AgregarLog(100, "[Central/" & nombre & "] " & operacion & ": " & codigo & ". No se repite la operación SQL.")

        If Not confirmacion AndAlso mysql IsNot Nothing AndAlso mysql.Number = -1 AndAlso CentralDisponible AndAlso
           canal IsNot Nothing AndAlso canal.State = ConnectionState.Open AndAlso canal IsNot cx_MySQL_Admin Then
            Dim marca As New Object()
            If pruebasPendientes.TryAdd(canal, marca) Then
                Dim pendiente As Task = ConfirmarCanalAsync(canal, marca)
            End If
        ElseIf confirmacion OrElse EsFalloDeTransporte(fallo, canal) Then
            NotificarDesconexionCentral()
        End If
    End Sub

    Private Async Function ConfirmarCanalAsync(canal As MySqlConnector.MySqlConnection, marca As Object) As Task
        ' Esperar fuera del bloqueo. La confirmación solo ejecuta SELECT 1.
        Await Task.Delay(3000).ConfigureAwait(False)
        SyncLock BloqueoCanal(canal)
            Dim actual As Object = Nothing
            If Not pruebasPendientes.TryGetValue(canal, actual) OrElse actual IsNot marca Then Return
            Try
                If Not CentralDisponible OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse
                   Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 Then Return
                ProbarCanalCentral(canal, True)
            Finally
                pruebasPendientes.TryRemove(canal, actual)
            End Try
        End SyncLock
    End Function

    Private Function ProbarCanalCentral(canal As MySqlConnector.MySqlConnection, confirmacion As Boolean) As Boolean
        Dim reloj = System.Diagnostics.Stopwatch.StartNew()
        Try
            If canal Is Nothing OrElse canal.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Using comando As New MySqlConnector.MySqlCommand("SELECT 1", canal)
                comando.CommandTimeout = 10
                comando.ExecuteScalar()
            End Using
            RegistrarActividadCentral(canal)
            Return True
        Catch ex As Exception
            RegistrarErrorCentral(ex, canal, If(confirmacion, "Confirmar disponibilidad", "Comprobar disponibilidad"), reloj, confirmacion)
            Return False
        End Try
    End Function

    Private Sub NotificarDesconexionCentral(Optional ByVal motivo As String = "")
        If Interlocked.Exchange(estadoConexionCentral, 0) = 1 OrElse Not String.IsNullOrWhiteSpace(motivo) Then
            intentosReconexionCentral = 0
            Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddMilliseconds(EsperaReconexionCentral(0)).Ticks)
            AgregarLog(100, "[Central] Conexión no disponible; primer reintento en 20 segundos.")
        End If
        If Not String.IsNullOrWhiteSpace(motivo) Then AgregarLog(100, "[Central] " & motivo)
        HabilitarEstatusConexionCentral(False)
        DetenerProcesoSP()
    End Sub

    Public Function DetectarEstadoConexionCentral() As Boolean
        For Each canal In New MySqlConnector.MySqlConnection() {cx_MySQL_Central, cx_MySQL_CentralAsync, cx_MySQL_CentralAsyncALM}
            Dim bloqueo = BloqueoCanal(canal)
            ' Un canal ocupado se comprueba al terminar su operación.
            If Not Monitor.TryEnter(bloqueo) Then Continue For
            Try
                If Not CentralDisponible Then Return False
                Dim ultima As DateTime
                If canal IsNot Nothing AndAlso canal.State = ConnectionState.Open Then
                    If pruebasPendientes.ContainsKey(canal) Then Continue For
                    If actividadCentral.TryGetValue(canal, ultima) AndAlso ultima > DateTime.UtcNow.AddSeconds(-60) Then Continue For
                End If
                If Not ProbarCanalCentral(canal, False) Then Return False
            Finally
                Monitor.Exit(bloqueo)
            End Try
        Next
        Return True
    End Function

    Private Sub CerrarConexionesCentrales()
        SyncLock bloqueoConexionCentral
            Interlocked.Exchange(estadoConexionCentral, 0)
            For Each canal In New MySqlConnector.MySqlConnection() {cx_MySQL_Central, cx_MySQL_CentralAsync, cx_MySQL_CentralAsyncALM, cx_MySQL_Admin}
                If canal Is Nothing Then Continue For
                SyncLock BloqueoCanal(canal)
                    pruebasPendientes.TryRemove(canal, Nothing)
                    actividadCentral.TryRemove(canal, Nothing)
                    Try
                        canal.Close()
                        MySqlConnector.MySqlConnection.ClearPool(canal)
                    Catch ex As Exception
                        LogEventos.Escribir("[Central] No se pudo liberar un canal: " & ex.GetType().Name)
                    End Try
                End SyncLock
            Next
        End SyncLock
    End Sub

    Private Sub RevisarConexionCentral()
        Try
            If Not CentralDisponible Then
                DetenerProcesoSP()
                SyncLock bloqueoProcesoSP
                    ' Esperar el fin del lote cancelado sin bloquear la interfaz ni cerrar sus canales.
                    If export_hosting_tarea IsNot Nothing AndAlso Not export_hosting_tarea.IsCompleted Then
                        Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddSeconds(5).Ticks)
                        Return
                    End If
                End SyncLock
            End If
            SyncLock bloqueoConexionCentral
                If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return
                If CentralDisponible Then
                    Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddSeconds(60).Ticks)
                    DetectarEstadoConexionCentral()
                Else
                    intentosReconexionCentral += 1
                    CerrarConexionesCentrales()
                    Dim conectado As Boolean = Not String.IsNullOrWhiteSpace(Me.CLUES) AndAlso Conectar_Central(Me.CLUES)
                    If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then
                        CerrarConexionesCentrales()
                        Return
                    End If
                    If conectado Then
                        Interlocked.Exchange(estadoConexionCentral, 1)
                        intentosReconexionCentral = 0
                        Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddSeconds(60).Ticks)
                        HabilitarEstatusConexionCentral(True)
                        AgregarLog(100, "[Central] Los tres canales están conectados.")
                    Else
                        CerrarConexionesCentrales()
                        Dim espera As Integer = EsperaReconexionCentral(intentosReconexionCentral)
                        Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddMilliseconds(espera).Ticks)
                        HabilitarEstatusConexionCentral(False)
                        AgregarLog(100, "[Central] Intento no completado; próximo intento en " & (espera \ 1000).ToString() & " segundos.")
                    End If
                End If
            End SyncLock
            If CentralDisponible Then ReiniciarProcesoSP()
        Catch ex As Exception
            Interlocked.Exchange(estadoConexionCentral, 0)
            DetenerProcesoSP()
            HabilitarEstatusConexionCentral(False)
            Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddMinutes(5).Ticks)
            AgregarLog(100, "[Central] Falló la comprobación: " & ex.GetType().Name & ". Próximo intento en cinco minutos.")
        Finally
            Interlocked.Exchange(comprobacionCentralActiva, 0)
        End Try
    End Sub

    Private Function HabilitarEstatusConexionLocal(ByVal valor As Boolean)

        If valor Then
            Me.btnConectarLocal.TextColor = Color.Green
        Else
            Me.btnConectarLocal.TextColor = Color.Crimson
        End If

    End Function

    Private Function Conectar_Central(clues) As Boolean

        ' Durante Load todavía no está iniciado el temporizador de reconexión.
        If load_init Then Interlocked.Exchange(comprobacionCentralActiva, 1)
        Try

            Dim Database As String = ""
            Dim Uid As String = ""
            Dim Pwd As String = ""

            ' ==================================================================================================================================
            Dim cadena_conexion_admin As String = "Server=histomedic.mx;Database=mirtheda_admin;Uid=mirtheda_root;Pwd=Bsapmd2cKb*5;SSL Mode=None;"
            If cx_MySQL_Admin.State = ConnectionState.Closed Then
                If Not Test_MySQL_Admin(cadena_conexion_admin) Then
                    Return False
                End If
            End If

            tb_ClienteData = tb_Recordset_MySQL_Admin("SELECT * FROM ssf_clientes WHERE clues = '" & clues & "'")
            If tb_ClienteData Is Nothing Then Return False
            If tb_ClienteData.Rows.Count = 0 Then
                AgregarLog(500, ".Error de Conexión con el Servidor. ")
                Return False
            End If

            Database = tb_ClienteData.Rows(0).Item("db_name").ToString
            Uid = tb_ClienteData.Rows(0).Item("db_user").ToString
            Pwd = tb_ClienteData.Rows(0).Item("db_pass").ToString
            ' ==================================================================================================================================


            Dim cadena_conexion As String = "Server=histomedic.mx;Database=" & Database & ";Uid=" & Uid & ";Pwd=" & Pwd & ";SSL Mode=None;"
            Dim conectado As Boolean = Test_MySQL_Central(cadena_conexion) AndAlso Test_MySQL_CentralAsync(cadena_conexion) AndAlso Test_MySQL_CentralAsyncALM(cadena_conexion)
            If conectado Then
                Interlocked.Exchange(estadoConexionCentral, 1)
                HabilitarEstatusConexionCentral(True)
            End If
            Return conectado

        Catch ex As Exception
            RegistrarErrorCentral(ex, cx_MySQL_Central, "Conectar_Central")
            Return False
        Finally
            If load_init Then Interlocked.Exchange(comprobacionCentralActiva, 0)
        End Try

        Return False

    End Function

    Private Function Conectar_Local() As Boolean

        If cx_MySQL_local.State = ConnectionState.Open Then
            Me.HabilitarEstatusConexionLocal(True)
            Return True
        End If

        If cx_MySQL_local.State = ConnectionState.Closed Then
            If Test_MySQL_local("server=" & IpServidor & ";Port=1865;uid=root;pwd=Bhytmd2cKb*5;database=histoclin") Then
                Test_MySQL_localAsync("server=" & IpServidor & ";Port=1865;uid=root;pwd=Bhytmd2cKb*5;database=histoclin")
                Test_MySQL_localAsyncALM("server=" & IpServidor & ";Port=1865;uid=root;pwd=Bhytmd2cKb*5;database=histoclin")
                Me.HabilitarEstatusConexionLocal(True)
                Return True
            End If
        End If

        Me.HabilitarEstatusConexionLocal(False)

        Return False

    End Function

    ''' <summary>
    ''' Obtiene la ip del servidor desde el registro de windows en: "LOCAL_MACHINE\SOFTWARE\HISTOCLIN\IpServidor" al cual apunta el sistema.
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub Get_IpServidor()

        Dim key_Clave As Microsoft.Win32.RegistryKey
        Try
            key_Clave = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SOFTWARE\histomedic\")
            IpServidor = key_Clave.GetValue("IpServidor", "127.0.0.1")
        Catch ex As Exception
        End Try

    End Sub

    Private Function Calcula_FechaActual() As Date

        Dim fecha As String
        fecha = Format(Today, "dd/MM/yyyy") & " " & Format(TimeOfDay, "HH:mm:ss")

        Return CDate(fecha)

    End Function

    Private Sub IniciarRutina()

        Try

            TimerEnlace.Enabled = False

            '======================================
            ' Rutinas Importar
            '======================================

            '- - Importar Cirugía agendada en el portal. - - -
            If CentralDisponible AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then
                Try
                    Me.ImportarCirugiaTemporal()
                Catch ex As Exception
                    LogEventos.Escribir("ImportarCirugiaTemporal. " & ex.Message)
                End Try
            End If

            '- - Servicios de Sistemas y Servicios Generales - - - - - - - - - - -
            If CentralDisponible AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then
                Try
                    ImportarTablasPortal()
                Catch ex As Exception
                    LogEventos.Escribir("ImportarTablasPortal. " & ex.GetType().Name)
                End Try
                Try
                    ImportarFirmasRecibido()
                Catch ex As Exception
                    LogEventos.Escribir("ImportarFirmasRecibido. " & ex.Message)
                End Try
            End If

            '- - Activo Fijo - - - - - - - - - - -
            If CentralDisponible AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then
                Try
                    ImportarFotoActivoFijo()
                Catch ex As Exception
                    LogEventos.Escribir("ImportarFotoActivoFijo. " & ex.Message)
                End Try
            End If


            ''======================================
            '' Rutinas Proceso Internos
            ''======================================

            '- - Notificacions Paquetes - - - - - - - - - - -
            Try
                Me.notificarAlertaProductoCantidadFueraPaquete()
            Catch ex As Exception
                LogEventos.Escribir("notificarAlertaProductoCantidadFueraPaquete. " & ex.Message)
            End Try




            ''======================================
            '' Rutinas Exportar
            ''======================================

            ''== Exportar Tablas de Sistema al Hosting
            If CentralDisponible AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then
                Try
                    Me.ExportarDataToHostingTablasEnlace()
                Catch ex As Exception
                    LogEventos.Escribir("ExportarDataToHostingTablasEnlace. " & ex.GetType().Name)
                End Try

                Try
                    Me.ExportarDataToHostingExpediente()
                Catch ex As Exception
                    LogEventos.Escribir("ExportarDataToHostingExpediente. " & ex.GetType().Name)
                End Try

                Try
                    Me.ExportarDataToHostingTablasEstudios()
                Catch ex As Exception
                    LogEventos.Escribir("ExportarDataToHostingTablasEstudios. " & ex.GetType().Name)
                End Try
            End If

            Me.ProgressBarX1.Value = 0


            ' ======================================
            ' Gestión de memoria del log en pantalla (mantener historial limpio sin reiniciar app)
            ' ======================================
            Try
                If lstLog.Items.Count > 100 Then
                    While lstLog.Items.Count > 50
                        lstLog.Items.RemoveAt(0)
                    End While
                End If
            Catch ex As Exception
            End Try

            TimerEnlace.Enabled = True

        Catch ex As Exception
            TimerEnlace.Enabled = True
            LogEventos.Escribir("Error general. " & ex.Message)
        End Try

    End Sub

    Private Sub txtLimitRegistros_TextChanged(ByVal sender As Object, ByVal e As EventArgs) Handles txtLimitRegistros.TextChanged
        Dim texto As String = txtLimitRegistros.Text
        Dim limite As Integer
        If Not Integer.TryParse(texto, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, limite) OrElse limite <= 0 Then
            limite = 2000
        End If
        Volatile.Write(limiteRegistrosExportacion, limite)
    End Sub

    Private Sub ExportarDataToHostingSP_Load(token As CancellationToken, exportar As Action)
        While Not token.IsCancellationRequested
            Try
                If CentralDisponible AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then exportar()
            Catch ex As Exception
                LogEventos.Escribir("Exportación " & exportar.Method.Name & ": " & ex.GetType().Name)
            End Try
            token.WaitHandle.WaitOne(1000)
        End While
    End Sub

    Private Sub EjecutarCargaEstudios(ByVal cadenaLocal As String, ByVal token As CancellationToken)
        Dim ultimoId As Long = 0
        While Not token.IsCancellationRequested
            If Not PuedeCargarEstudios(token) Then
                token.WaitHandle.WaitOne(1000)
                Continue While
            End If

            Try
                Using conexion As New MySqlConnector.MySqlConnection(cadenaLocal)
                    conexion.Open()
                    If PuedeCargarEstudios(token) Then ExportarArchivosEstudiosEscritos(conexion, token, ultimoId)
                End Using
            Catch ex As Exception
                LogEventos.Escribir("ExportarArchivosEstudiosEscritos: " & ex.GetType().Name)
            End Try
            token.WaitHandle.WaitOne(30000)
        End While
    End Sub

    Private Function PuedeCargarEstudios(ByVal token As CancellationToken) As Boolean
        Return Not token.IsCancellationRequested AndAlso CentralDisponible AndAlso
               Volatile.Read(robotActivo) = 1 AndAlso Volatile.Read(cerrandoRobot) = 0
    End Function

    Private Sub ExportarArchivosEstudiosEscritos(ByVal conexion As MySqlConnector.MySqlConnection,
                                                 ByVal token As CancellationToken, ByRef ultimoId As Long)
        Const tamanoLote As Integer = 5
        Using pendientes As New DataTable()
            Using consulta As New MySqlConnector.MySqlCommand(
                "SELECT Id, documento_ftp FROM tb_estudiosapoyoresescrito_ftp WHERE sinc = 1 AND Id > @ultimoId ORDER BY Id LIMIT @limite", conexion)
                consulta.Parameters.AddWithValue("@ultimoId", ultimoId)
                consulta.Parameters.AddWithValue("@limite", tamanoLote)
                Using lector As MySqlConnector.MySqlDataReader = consulta.ExecuteReader()
                    pendientes.Load(lector)
                End Using
            End Using
            If pendientes.Rows.Count = 0 Then
                ultimoId = 0
                Return
            End If

            Dim unidad As String = Me.CLUES.Trim()
            If Not System.Text.RegularExpressions.Regex.IsMatch(unidad, "\A[A-Za-z0-9]+\z") Then
                LogEventos.Escribir("Archivos de estudios escritos: falta un CLUES válido. Los archivos siguen pendientes.")
                Return
            End If
            Dim carpetaLocal As String = Me.FTP_IP.TrimEnd("/"c) & "/TB_ESTUDIOSAPOYORESESCRITO/"
            Dim carpetaLaboratorio As String = FTP_Remoto_Host & "/portal.histomedic.mx/Assets/files/laboratorio"
            Dim carpetaPortal As String = carpetaLaboratorio & "/" & Uri.EscapeDataString(unidad)
            AsegurarCarpetaEstudiosPortal(carpetaLaboratorio)
            AsegurarCarpetaEstudiosPortal(carpetaPortal)

            For Each fila As DataRow In pendientes.Rows
                If Not PuedeCargarEstudios(token) Then Return
                Dim id As Long = Convert.ToInt64(fila("Id"))
                ultimoId = id
                Dim temporal As String = Nothing
                Try
                    Dim referencia As String = fila("documento_ftp").ToString()
                    Dim nombre As String = Path.GetFileName(referencia)
                    If String.IsNullOrWhiteSpace(nombre) OrElse nombre <> referencia OrElse nombre = "." OrElse nombre = ".." OrElse
                       nombre.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 Then
                        Throw New InvalidOperationException("El registro no contiene un nombre de archivo válido.")
                    End If

                    Dim segmento As String = Uri.EscapeDataString(nombre)
                    temporal = Path.GetTempFileName()
                    My.Computer.Network.DownloadFile(carpetaLocal & segmento, temporal, Me.FTP_USUARIO, Me.FTP_PASSWORD, False, 15000, True)
                    If Not PuedeCargarEstudios(token) Then Return
                    Dim solicitud As FtpWebRequest = CrearSolicitudFtpEstudios(carpetaPortal & "/" & segmento, WebRequestMethods.Ftp.UploadFile)
                    Using archivo As FileStream = File.OpenRead(temporal)
                        If archivo.Length = 0 Then Throw New IOException("El archivo local está vacío.")
                        solicitud.ContentLength = archivo.Length
                        Using salida As Stream = solicitud.GetRequestStream()
                            archivo.CopyTo(salida)
                        End Using
                    End Using
                    Using respuesta As FtpWebResponse = DirectCast(solicitud.GetResponse(), FtpWebResponse)
                        If CInt(respuesta.StatusCode) < 200 OrElse CInt(respuesta.StatusCode) >= 300 Then Throw New IOException("El FTP no confirmó la carga.")
                    End Using

                    Using confirmar As New MySqlConnector.MySqlCommand(
                        "UPDATE tb_estudiosapoyoresescrito_ftp SET sinc = 0 WHERE Id = @id AND sinc = 1 AND documento_ftp <=> @referencia", conexion)
                        confirmar.Parameters.AddWithValue("@id", id)
                        confirmar.Parameters.AddWithValue("@referencia", referencia)
                        If confirmar.ExecuteNonQuery() <> 1 Then
                            LogEventos.Escribir("Archivos de estudios escritos: el FTP confirmó la carga, pero no se cerró el pendiente ID " & id & ".")
                        End If
                    End Using
                Catch ex As WebException
                    Using respuesta As FtpWebResponse = TryCast(ex.Response, FtpWebResponse)
                        Dim estado As String = If(respuesta Is Nothing, ex.Status.ToString(), CInt(respuesta.StatusCode).ToString())
                        LogEventos.Escribir("Archivos de estudios escritos: transferencia pendiente para ID " & id & ". FTP " & estado & ".")
                    End Using
                Catch ex As Exception
                    LogEventos.Escribir("Archivos de estudios escritos: transferencia pendiente para ID " & id & ". " & ex.GetType().Name & ".")
                Finally
                    If temporal IsNot Nothing Then
                        Try
                            File.Delete(temporal)
                        Catch ex As Exception
                            LogEventos.Escribir("Archivos de estudios escritos: no se pudo limpiar el temporal del ID " & id & ".")
                        End Try
                    End If
                End Try
            Next
            If pendientes.Rows.Count < tamanoLote Then ultimoId = 0
        End Using
    End Sub

    Private Sub AsegurarCarpetaEstudiosPortal(ByVal carpeta As String)
        Try
            Using respuesta As FtpWebResponse = DirectCast(CrearSolicitudFtpEstudios(carpeta, WebRequestMethods.Ftp.MakeDirectory).GetResponse(), FtpWebResponse)
            End Using
        Catch ex As WebException
            Using respuesta As FtpWebResponse = TryCast(ex.Response, FtpWebResponse)
                If respuesta Is Nothing OrElse respuesta.StatusCode <> FtpStatusCode.ActionNotTakenFileUnavailable Then Throw
            End Using
            ' El servidor también devuelve 550 si la carpeta ya existe; verificar que sea accesible.
            Using respuesta As FtpWebResponse = DirectCast(CrearSolicitudFtpEstudios(carpeta & "/", WebRequestMethods.Ftp.ListDirectory).GetResponse(), FtpWebResponse)
                Using listado As Stream = respuesta.GetResponseStream()
                    listado.CopyTo(Stream.Null)
                End Using
            End Using
        End Try
    End Sub

    Private Function CrearSolicitudFtpEstudios(ByVal ruta As String, ByVal metodo As String) As FtpWebRequest
        Dim solicitud As FtpWebRequest = DirectCast(WebRequest.Create(ruta), FtpWebRequest)
        solicitud.Method = metodo
        solicitud.Credentials = New NetworkCredential(FTP_Remoto_Usuario, FTP_Remoto_Password)
        solicitud.UseBinary = True
        solicitud.UsePassive = True
        solicitud.KeepAlive = False
        solicitud.Timeout = 15000
        solicitud.ReadWriteTimeout = 15000
        Return solicitud
    End Function

    ''' <summary>
    ''' Sube al hosting el bloque de tablas que no estan en GetQuery_TablasAlmacen, GetQuery_TablasEnlace, GetQuery_TablasEstudios, GetQuery_TablasMedicas
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub ExportarDataToHostingSP()

        If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (cts IsNot Nothing AndAlso cts.IsCancellationRequested) Then Return
        Try

            Dim limittext As String = Volatile.Read(limiteRegistrosExportacion).ToString(System.Globalization.CultureInfo.InvariantCulture)

            Dim tb_his_replica_local As DataTable
            Dim tablasOtrasRutas As String = String.Join(", ", {GetQuery_TablasAlmacen(), GetQuery_TablasEnlace(),
                                                               GetQuery_TablasEstudios(), GetQuery_TablasMedicas()})
            tb_his_replica_local = tb_Recordset_MySQL_localAsync("Select * from his_replica " & _
                                                                 "WHERE " & _
                                                                 "tabla_afectada NOT IN (" & tablasOtrasRutas & ") and " & _
                                                                 "sinc = 1 " & _
                                                                 "order by id LIMIT " & limittext & "")

            Dim tb_temp_insert As DataTable
            If tb_his_replica_local.Rows.Count = 0 Then
                Update_CentralAsync("fchactual", _
                               "fchActual = current_timestamp", _
                               "Id", 1)
                Exit Sub
            End If

            Dim campo_llave As String = ""
            Dim campo_llave_value_id As Integer = 0
            Dim fecha_str As String = ""
            Dim campo_nombre As String = ""

            ' Cache de Esquemas y Llaves Primarias para optimizar el rendimiento
            Dim columnCache As New Dictionary(Of String, DataTable)()
            Dim primaryKeyCache As New Dictionary(Of String, String)()

            Try
                If lstLog.InvokeRequired Then
                    lstLog.Invoke(Sub()
                                      Me.ProgressBarX_SP.Minimum = 0
                                      Me.ProgressBarX_SP.Maximum = tb_his_replica_local.Rows.Count
                                      Me.ProgressBarX_SP.Text = "0 de " & tb_his_replica_local.Rows.Count
                                  End Sub)
                Else
                    Me.ProgressBarX_SP.Minimum = 0
                    Me.ProgressBarX_SP.Maximum = tb_his_replica_local.Rows.Count
                    Me.ProgressBarX_SP.Text = "0 de " & tb_his_replica_local.Rows.Count
                End If
            Catch ex2 As Exception
            End Try

            Dim set_value_row As String = ""

            For i As Integer = 0 To tb_his_replica_local.Rows.Count - 1

                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (cts IsNot Nothing AndAlso cts.IsCancellationRequested) Then Return

                Dim table_name As String = tb_his_replica_local.Rows(i).Item("tabla_afectada").ToString

                Dim set_value As String = ""

                ' Obtener llave primaria de cachÃ© o de BD
                If Not primaryKeyCache.TryGetValue(table_name, campo_llave) Then
                    Dim filtroLlave As String = "Extra = 'auto_increment'"
                    If String.Equals(table_name, "tb_transsang_solicitud_complemento", StringComparison.OrdinalIgnoreCase) Then
                        filtroLlave = "`Key` = 'PRI'"
                    End If
                    Using esquema As DataTable = tb_Recordset_MySQL_localAsync("SHOW COLUMNS FROM " & table_name & " WHERE " & filtroLlave)
                        campo_llave = If(esquema.Rows.Count = 1, esquema.Rows(0).Item("Field").ToString(), "")
                    End Using
                    If campo_llave <> "" Then primaryKeyCache(table_name) = campo_llave
                End If

                If String.IsNullOrWhiteSpace(campo_llave) Then
                    AgregarLog(100, "Réplica: no se pudo identificar una llave local de " & table_name & ". El movimiento sigue pendiente.")
                    Continue For
                End If

                If tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "INSERT" Then

                    Dim esDetalleServicio As Boolean = String.Equals(table_name, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase)
                    Dim altaConIdDelPortal As Boolean = esDetalleServicio OrElse String.Equals(table_name, "tb_servicios_sistemas", StringComparison.OrdinalIgnoreCase)
                    campo_llave_value_id = tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString
                    Dim lecturaCompleta As Boolean
                    tb_temp_insert = tb_Recordset_MySQL_localAsync("Select * from " & table_name & " where " & campo_llave & " = " & campo_llave_value_id & "",
                                                                 lecturaCompleta:=lecturaCompleta)

                    If altaConIdDelPortal AndAlso tb_temp_insert.Rows.Count = 1 Then
                        If Not tb_temp_insert.Columns.Contains("guid_system") OrElse String.IsNullOrWhiteSpace(tb_temp_insert.Rows(0)("guid_system").ToString()) Then
                            AgregarLog(100, "Réplica: falta guid_system para el alta de " & table_name & ", ID local " & campo_llave_value_id & ". Sigue pendiente.")
                            Continue For
                        End If
                        If esDetalleServicio AndAlso Not ResolverServicioDelDetalle(tb_temp_insert.Rows(0)) Then Continue For
                    End If

                    Dim archivos As New Dictionary(Of String, Byte())()
                    If tb_temp_insert.Rows.Count = 1 Then

                        Dim tb_campos As DataTable = Nothing
                        If Not columnCache.TryGetValue(table_name, tb_campos) Then
                            tb_campos = tb_Recordset_MySQL_localAsync("SHOW COLUMNS FROM " & table_name & ";")
                            columnCache(table_name) = tb_campos
                        End If

                        For col As Integer = 0 To tb_campos.Rows.Count - 1

                            campo_nombre = tb_campos.Rows(col).Item("Field").ToString
                            If altaConIdDelPortal AndAlso (String.Equals(campo_nombre, campo_llave, StringComparison.OrdinalIgnoreCase) OrElse
                                                         String.Equals(campo_nombre, "sinc_system", StringComparison.OrdinalIgnoreCase)) Then Continue For

                            Dim tipo As String = ""
                            tipo = tb_campos.Rows(col).Item("Type")
                            Dim texto_buscar As String = tipo
                            If texto_buscar.ToLower().Contains("int") Then
                                tipo = "int"
                            End If

                            If tipo = "date" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "datetime" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd HH:mm:ss") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "longblob" Then
                                If Not tb_temp_insert.Rows(0).IsNull(col) Then
                                    archivos.Add(campo_nombre, DirectCast(tb_temp_insert.Rows(0).Item(col), Byte()))
                                End If

                            ElseIf tipo = "int" Then
                                Dim campo_int As String = ""
                                Try
                                    If tb_temp_insert.Rows(0).Item(col).ToString = "" Then
                                        campo_int = "null"
                                    Else
                                        campo_int = tb_temp_insert.Rows(0).Item(col).ToString
                                    End If
                                Catch ex As Exception
                                    campo_int = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & campo_int & ", "

                            Else

                                set_value_row = ""
                                set_value_row = tb_temp_insert.Rows(0).Item(col).ToString
                                set_value_row = set_value_row.Replace("'", "\'")
                                set_value = set_value & " " & campo_nombre & " = '" & set_value_row & "', "
                            End If

                        Next

                        Dim caracterARemover As Char = " "
                        set_value = set_value.TrimEnd(New Char() {caracterARemover})

                        Dim caracterARemover_coma As Char = ","
                        set_value = set_value.TrimEnd(New Char() {caracterARemover_coma})

                    End If

                    If CompletarAltaReplica(table_name, campo_llave, campo_llave_value_id, set_value, tb_temp_insert, archivos,
                                           tb_his_replica_local.Rows(i), lecturaCompleta, AddressOf Update_localAsync,
                                           AddressOf Insert_CentralAsync, AddressOf tb_Recordset_MySQL_CentralAsync, AddressOf Update_FotoSistema_CentralAsync, AddressOf Update_CentralAsync) Then
                        Update_CentralAsync("fchactual", "fchActual = current_timestamp", "Id", 1)
                        Update_localAsync("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                    End If


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "UPDATE" Then

                    Dim idActual As Long
                    If String.IsNullOrEmpty(campo_llave) OrElse Not Long.TryParse(tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString(), idActual) Then
                        AgregarLog(100, "Réplica: no se pudo leer la llave local de " & table_name & ". El UPDATE sigue pendiente.")
                        Continue For
                    End If

                    Dim lecturaCompleta As Boolean
                    Using datosLocales As DataTable = tb_Recordset_MySQL_localAsync("SELECT * FROM " & table_name & " WHERE " & campo_llave & " = " & idActual.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                                  lecturaCompleta:=lecturaCompleta)
                        If String.Equals(table_name, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase) AndAlso
                           datosLocales.Rows.Count = 1 AndAlso Not ResolverServicioDelDetalle(datosLocales.Rows(0)) Then Continue For
                        If CompletarActualizacionReplica(table_name, campo_llave, idActual, datosLocales, tb_his_replica_local.Rows(i), lecturaCompleta,
                                                           AddressOf tb_Recordset_MySQL_CentralAsync, AddressOf Update_localAsync, AddressOf Update_CentralAsync) Then
                            Update_CentralAsync("fchactual", "fchActual = current_timestamp", "Id", 1)
                            Update_localAsync("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                        End If
                    End Using


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "DELETE" Then

                    If ProcesarBorradoReplica(table_name, tb_his_replica_local.Rows(i),
                                             Function(sql) tb_Recordset_MySQL_localAsync(sql),
                                             Function(sql, clave) tb_Recordset_MySQL_CentralAsync(sql, clave),
                                             AddressOf Delete_CentralAsync,
                                             Function(sql, parametros) Update_localAsync(sql, parametros, True)) Then
                        Update_CentralAsync("fchactual", "fchActual = current_timestamp", "Id", 1)
                    End If

                End If

                ' Optimización del progreso de la barra de progreso (throttling de UI)
                Dim current_val As Integer = i + 1
                If i Mod 10 = 0 OrElse i = tb_his_replica_local.Rows.Count - 1 Then
                    Try
                        If ProgressBarX_SP.InvokeRequired Then
                            ProgressBarX_SP.Invoke(Sub()
                                                       Me.ProgressBarX_SP.Value = current_val
                                                       Me.ProgressBarX_SP.Text = current_val.ToString() & " de " & tb_his_replica_local.Rows.Count
                                                   End Sub)
                        Else
                            Me.ProgressBarX_SP.Value = current_val
                            Me.ProgressBarX_SP.Text = current_val.ToString() & " de " & tb_his_replica_local.Rows.Count
                        End If
                    Catch ex2 As Exception
                    End Try
                End If

            Next

            '== Eliminar Cargados === 
            LimpiarReplicaProcesada(cx_MySQL_localAsync, tablasOtrasRutas, excluir:=True)
            '== Eliminar Cargados === 

            Try
                If ProgressBarX_SP.InvokeRequired Then
                    ProgressBarX_SP.Invoke(Sub() Me.ProgressBarX_SP.Value = 0)
                Else
                    Me.ProgressBarX_SP.Value = 0
                End If
            Catch ex2 As Exception
            End Try

        Catch ex As Exception
            AgregarLog(500, "Error desconocido en ExportarDataToHosting: " & ex.Message)
        End Try

    End Sub


    Private Sub ExportarDataToHostingSP_Almacen()

        If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (cts IsNot Nothing AndAlso cts.IsCancellationRequested) Then Return
        Try

            Dim limittext As String = Volatile.Read(limiteRegistrosExportacion).ToString(System.Globalization.CultureInfo.InvariantCulture)

            Dim tb_his_replica_local As DataTable
            tb_his_replica_local = tb_Recordset_MySQL_localAsyncALM("Select * from his_replica " & _
                                                                 "WHERE " & _
                                                                 "tabla_afectada IN (" & _
                                                                 "" & GetQuery_TablasAlmacen() & "" & _
                                                                 ") and " & _
                                                                 "sinc = 1 " & _
                                                                 "order by id LIMIT " & limittext & "")
            Dim tb_temp_insert As DataTable
            If tb_his_replica_local.Rows.Count = 0 Then
                Update_CentralAsyncALM("fchactual", _
                               "fchActual = current_timestamp", _
                               "Id", 1)
                Exit Sub
            End If

            Dim campo_llave As String = ""
            Dim campo_llave_value_id As Integer = 0
            Dim fecha_str As String = ""
            Dim campo_nombre As String = ""

            ' Cache de Esquemas y Llaves Primarias para optimizar el rendimiento
            Dim columnCache As New Dictionary(Of String, DataTable)()
            Dim primaryKeyCache As New Dictionary(Of String, String)()

            Try
                If ProgressBarX_SPALM.InvokeRequired Then
                    lstLog.Invoke(Sub()
                                      Me.ProgressBarX_SPALM.Minimum = 0
                                      Me.ProgressBarX_SPALM.Maximum = tb_his_replica_local.Rows.Count
                                      Me.ProgressBarX_SPALM.Text = "0 de " & tb_his_replica_local.Rows.Count
                                  End Sub)
                Else
                    Me.ProgressBarX_SPALM.Minimum = 0
                    Me.ProgressBarX_SPALM.Maximum = tb_his_replica_local.Rows.Count
                    Me.ProgressBarX_SPALM.Text = "0 de " & tb_his_replica_local.Rows.Count
                End If
            Catch ex2 As Exception
            End Try

            Dim set_value_row As String = ""

            For i As Integer = 0 To tb_his_replica_local.Rows.Count - 1
                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (cts IsNot Nothing AndAlso cts.IsCancellationRequested) Then Return


                Dim table_name As String = tb_his_replica_local.Rows(i).Item("tabla_afectada").ToString

                Dim set_value As String = ""

                ' Obtener llave primaria de cachÃ© o de BD
                If Not primaryKeyCache.TryGetValue(table_name, campo_llave) Then
                    Dim tb_campo_llave As DataTable = tb_Recordset_MySQL_localAsyncALM("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                    If tb_campo_llave.Rows.Count > 0 Then
                        campo_llave = tb_campo_llave.Rows(0).Item("Field").ToString
                    Else
                        campo_llave = ""
                    End If
                    primaryKeyCache(table_name) = campo_llave
                End If

                If tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "INSERT" Then

                    campo_llave_value_id = tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString
                    Dim lecturaCompleta As Boolean
                    tb_temp_insert = tb_Recordset_MySQL_localAsyncALM("Select * from " & table_name & " where " & campo_llave & " = " & campo_llave_value_id & "",
                                                                 lecturaCompleta:=lecturaCompleta)

                    Dim archivos As New Dictionary(Of String, Byte())()
                    If tb_temp_insert.Rows.Count = 1 Then

                        Dim tb_campos As DataTable = Nothing
                        If Not columnCache.TryGetValue(table_name, tb_campos) Then
                            tb_campos = tb_Recordset_MySQL_localAsyncALM("SHOW COLUMNS FROM " & table_name & ";")
                            columnCache(table_name) = tb_campos
                        End If

                        For col As Integer = 0 To tb_campos.Rows.Count - 1

                            campo_nombre = tb_campos.Rows(col).Item("Field").ToString

                            Dim tipo As String = ""
                            tipo = tb_campos.Rows(col).Item("Type")
                            Dim texto_buscar As String = tipo
                            If texto_buscar.ToLower().Contains("int") Then
                                tipo = "int"
                            End If

                            If tipo = "date" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "datetime" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd HH:mm:ss") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "longblob" Then
                                If Not tb_temp_insert.Rows(0).IsNull(col) Then
                                    archivos.Add(campo_nombre, DirectCast(tb_temp_insert.Rows(0).Item(col), Byte()))
                                End If

                            ElseIf tipo = "int" Then
                                Dim campo_int As String = ""
                                Try
                                    If tb_temp_insert.Rows(0).Item(col).ToString = "" Then
                                        campo_int = "null"
                                    Else
                                        campo_int = tb_temp_insert.Rows(0).Item(col).ToString
                                    End If
                                Catch ex As Exception
                                    campo_int = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & campo_int & ", "

                            Else

                                set_value_row = ""
                                set_value_row = tb_temp_insert.Rows(0).Item(col).ToString
                                set_value_row = set_value_row.Replace("'", "\'")
                                set_value = set_value & " " & campo_nombre & " = '" & set_value_row & "', "
                            End If

                        Next

                        Dim caracterARemover As Char = " "
                        set_value = set_value.TrimEnd(New Char() {caracterARemover})

                        Dim caracterARemover_coma As Char = ","
                        set_value = set_value.TrimEnd(New Char() {caracterARemover_coma})

                    End If

                    If CompletarAltaReplica(table_name, campo_llave, campo_llave_value_id, set_value, tb_temp_insert, archivos,
                                           tb_his_replica_local.Rows(i), lecturaCompleta, AddressOf Update_localAsyncALM,
                                           AddressOf Insert_CentralAsyncALM, AddressOf tb_Recordset_MySQL_CentralAsyncALM, AddressOf Update_FotoSistema_CentralAsyncALM, AddressOf Update_CentralAsyncALM) Then
                        Update_CentralAsyncALM("fchactual", "fchActual = current_timestamp", "Id", 1)
                        Update_localAsyncALM("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                    End If


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "UPDATE" Then

                    Dim idActual As Long
                    If String.IsNullOrEmpty(campo_llave) OrElse Not Long.TryParse(tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString(), idActual) Then
                        AgregarLog(100, "Réplica: no se pudo leer la llave local de " & table_name & ". El UPDATE sigue pendiente.")
                        Continue For
                    End If

                    Dim lecturaCompleta As Boolean
                    Using datosLocales As DataTable = tb_Recordset_MySQL_localAsyncALM("SELECT * FROM " & table_name & " WHERE " & campo_llave & " = " & idActual.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                                  lecturaCompleta:=lecturaCompleta)
                        If CompletarActualizacionReplica(table_name, campo_llave, idActual, datosLocales, tb_his_replica_local.Rows(i), lecturaCompleta,
                                                           AddressOf tb_Recordset_MySQL_CentralAsyncALM, AddressOf Update_localAsyncALM, AddressOf Update_CentralAsyncALM) Then
                            Update_CentralAsyncALM("fchactual", "fchActual = current_timestamp", "Id", 1)
                            Update_localAsyncALM("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                        End If
                    End Using


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "DELETE" Then

                    If ProcesarBorradoReplica(table_name, tb_his_replica_local.Rows(i),
                                             Function(sql) tb_Recordset_MySQL_localAsyncALM(sql),
                                             Function(sql, clave) tb_Recordset_MySQL_CentralAsyncALM(sql, clave),
                                             AddressOf Delete_CentralAsyncALM,
                                             Function(sql, parametros) Update_localAsyncALM(sql, parametros, True)) Then
                        Update_CentralAsyncALM("fchactual", "fchActual = current_timestamp", "Id", 1)
                    End If

                End If

                ' OptimizaciÃ³n del progreso de la barra de progreso (throttling de UI)
                Dim current_val As Integer = i + 1
                If i Mod 10 = 0 OrElse i = tb_his_replica_local.Rows.Count - 1 Then
                    Try
                        If ProgressBarX_SPALM.InvokeRequired Then
                            ProgressBarX_SPALM.Invoke(Sub()
                                                          Me.ProgressBarX_SPALM.Value = current_val
                                                          Me.ProgressBarX_SPALM.Text = current_val.ToString() & " de " & tb_his_replica_local.Rows.Count
                                                      End Sub)
                        Else
                            Me.ProgressBarX_SPALM.Value = current_val
                            Me.ProgressBarX_SPALM.Text = current_val.ToString() & " de " & tb_his_replica_local.Rows.Count
                        End If
                    Catch ex2 As Exception
                    End Try
                End If

            Next

            '== Eliminar Cargados === 
            LimpiarReplicaProcesada(cx_MySQL_localAsyncALM, GetQuery_TablasAlmacen())
            '== Eliminar Cargados === 

            Try
                If ProgressBarX_SPALM.InvokeRequired Then
                    ProgressBarX_SPALM.Invoke(Sub() Me.ProgressBarX_SPALM.Value = 0)
                Else
                    Me.ProgressBarX_SPALM.Value = 0
                End If
            Catch ex2 As Exception
            End Try

        Catch ex As Exception
            AgregarLog(500, "Error desconocido en ExportarDataToHosting ALM: " & ex.Message)
        End Try

    End Sub

    Private Function GetQuery_TablasPortal() As String()
        ' Procesar primero la cabecera para poder resolver servicio_id del detalle.
        Return {"tb_servicios_sistemas", "tb_servicios_sistemas_detalle"}
    End Function

    Private Function GetQuery_TablasMedicas() As String

        Dim tablas As String = ""
        tablas = "'tb_alertas', " & _
                "'tb_anest_hojatransanestesica', " & _
                "'tb_antecedente', " & _
                "'tb_antecedente_aux', " & _
                "'tb_antecedente_neonatal', " & _
                "'tb_antecedente_obstetricia', " & _
                "'tb_antecedente_pediatria', " & _
                "'tb_antecedente_psicologia', " & _
                "'tb_antecedente_rn', " & _
                "'tb_antecedente_terapialenguaje', " & _
                "'tb_antecedente_tl_lenguaje', " & _
                "'tb_antecedentesanestesicos', " & _
                "'tb_antecedentesquirurgicos', " & _
                "'tb_apysistem', " & _
                "'tb_cirugias', " & _
                "'tb_cirugias_ftp', " & _
                "'tb_cirugiascontrol_mo', " & _
                "'tb_citas', " & _
                "'tb_citas_online', " & _
                "'tb_citasservicios', " & _
                "'tb_consulta', " & _
                "'tb_cortecaja', " & _
                "'tb_ctlnutricionmenor', " & _
                "'tb_cuentasxcobrar', " & _
                "'tb_cuestionario', " & _
                "'tb_cx_motivocancelacion', " & _
                "'tb_diagnostico', " & _
                "'tb_diarreaira', " & _
                "'tb_discapacidades', " & _
                "'tb_ece_historico', " & _
                "'tb_ece_historico_compl', " & _
                "'tb_ece_historico_ftp', " & _
                "'tb_enf_admonmed', " & _
                "'tb_enf_aldrete', " & _
                "'tb_enf_alojamientoconjunto', " & _
                "'tb_enf_balanceliquidos', " & _
                "'tb_enf_balanceliquidos_terapias', " & _
                "'tb_enf_balanceliquidosobs', " & _
                "'tb_enf_balanceliquidosobs_terapias', " & _
                "'tb_enf_balanceliquidosterapia', " & _
                "'tb_enf_caidas', " & _
                "'tb_enf_caidas_jhd_modif', " & _
                "'tb_enf_conclusionesmed', " & _
                "'tb_enf_conteomaterial', " & _
                "'tb_enf_controlmat', " & _
                "'tb_enf_dolor', " & _
                "'tb_enf_dolor_intervenciones', " & _
                "'tb_enf_dolor_neonatos', " & _
                "'tb_enf_edusalud', " & _
                "'tb_enf_formdieta', " & _
                "'tb_enf_h_dispositivo', " & _
                "'tb_enf_h_drenaje', " & _
                "'tb_enf_h_gasometrico', " & _
                "'tb_enf_h_inhaloterapia', " & _
                "'tb_enf_h_lab', " & _
                "'tb_enf_h_neurologico', " & _
                "'tb_enf_h_respiratorio', " & _
                "'tb_enf_listacxsegura', " & _
                "'tb_enf_listacxsegura_hnam', " & _
                "'tb_enf_observaciones', " & _
                "'tb_enf_obstetricia', " & _
                "'tb_enf_reactivos', " & _
                "'tb_enf_signosvitales', " & _
                "'tb_enf_solicitud_dietas', " & _
                "'tb_enf_somatometria', " & _
                "'tb_enf_ulceras', " & _
                "'tb_enf_ulcerasq', " & _
                "'tb_esp_alego_notas', " & _
                "'tb_esp_alg_inmunoterapia', " & _
                "'tb_esp_alg_inmunoterapia_detalle', " & _
                "'tb_esp_alg_pruebascutaneas', " & _
                "'tb_esp_alg_pruebascutaneas2', " & _
                "'tb_esp_dial_controltx', " & _
                "'tb_esp_end_crecimiento', " & _
                "'tb_esp_end_graficos', " & _
                "'tb_esp_end_graficos_ftp', " & _
                "'tb_esp_gineco_controlembarazo', " & _
                "'tb_esp_gineco_crecuterino', " & _
                "'tb_esp_gineco_crecuterino_ftp', " & _
                "'tb_esp_gineco_evolucionobstetrica', " & _
                "'tb_esp_gineco_indiceganancia', " & _
                "'tb_esp_gineco_notaposparto', " & _
                "'tb_esp_gineco_notaposparto_ftp', " & _
                "'tb_esp_gineco_part_enc', " & _
                "'tb_esp_gineco_part_fcf', " & _
                "'tb_esp_gineco_riesreprobst', " & _
                "'tb_esp_gineco_tamizajeobst', " & _
                "'tb_esp_gineco_tamizajeobst2', " & _
                "'tb_esp_gineco_vigila_0datosiniciales', " & _
                "'tb_esp_gineco_vigila_1mitademb', " & _
                "'tb_esp_gineco_vigila_2mitademb_esquema', " & _
                "'tb_esp_gineco_vigila_2mitademb_esquema_ftp', " & _
                "'tb_esp_inh_controltx', " & _
                "'tb_esp_inh_controlventmec', " & _
                "'tb_esp_nefro_controlhemodialisis', " & _
                "'tb_esp_nefro_controlhemodialisis_detalle', " & _
                "'tb_esp_neo_vrn_apgar', " & _
                "'tb_esp_neo_vrn_ballard', " & _
                "'tb_esp_neo_vrn_capurro', " & _
                "'tb_esp_neo_vrn_grafeg', " & _
                "'tb_esp_neo_vrn_silverman', " & _
                "'tb_esp_nut_caractalim', " & _
                "'tb_esp_nut_datosbioquimicos', " & _
                "'tb_esp_nut_datosclinicos', " & _
                "'tb_esp_nut_diagnosticonutricional', " & _
                "'tb_esp_nut_escalaestres', " & _
                "'tb_esp_nut_graficos', " & _
                "'tb_esp_nut_historiaclinicodietetica', " & _
                "'tb_esp_nut_historiadietahabifrecalim', " & _
                "'tb_esp_nut_medantropometricas', " & _
                "'tb_esp_nut_medicionesantropomtricas', " & _
                "'tb_esp_nut_planalimentacion', " & _
                "'tb_esp_nut_r24horas', " & _
                "'tb_esp_nut_r24horas_detalle', " & _
                "'tb_esp_nut_solnutparped', " & _
                "'tb_esp_odonto_analisissocial', " & _
                "'tb_esp_odonto_aparatologia', " & _
                "'tb_esp_odonto_aparatologiadetalle', " & _
                "'tb_esp_odonto_atencionespecializada', " & _
                "'tb_esp_odonto_biberon', " & _
                "'tb_esp_odonto_caractalim', " & _
                "'tb_esp_odonto_cirugias', " & _
                "'tb_esp_odonto_clasificacion', " & _
                "'tb_esp_odonto_cotizacion', " & _
                "'tb_esp_odonto_cotizacion_detalle', " & _
                "'tb_esp_odonto_craneofacial', " & _
                "'tb_esp_odonto_cuestionario', " & _
                "'tb_esp_odonto_despsicomotor', " & _
                "'tb_esp_odonto_expregiones', " & _
                "'tb_esp_odonto_famreverso', " & _
                "'tb_esp_odonto_gabinete', " & _
                "'tb_esp_odonto_highabalim', " & _
                "'tb_esp_odonto_hmortodoncia', " & _
                "'tb_esp_odonto_hojaurgencias', " & _
                "'tb_esp_odonto_lph', " & _
                "'tb_esp_odonto_oclusion', " & _
                "'tb_esp_odonto_odontograma', " & _
                "'tb_esp_odonto_odontograma_ftp', " & _
                "'tb_esp_odonto_pieza_clasificacion', " & _
                "'tb_esp_odonto_pieza_notastrabajo', " & _
                "'tb_esp_odonto_plantratgeneral', " & _
                "'tb_esp_onco_aspirado', " & _
                "'tb_esp_onco_hojaquimio', " & _
                "'tb_esp_onco_regnalcancer', " & _
                "'tb_esp_onco_regnalcancerfam', " & _
                "'tb_esp_ped_triagepediatrico', " & _
                "'tb_esp_psic_cuestionarioinventariorasgoestado', " & _
                "'tb_esp_psic_cuestionariozung', " & _
                "'tb_esp_psic_escalaautoevaluacion', " & _
                "'tb_esp_psic_escalafamhijos', " & _
                "'tb_esp_psic_escalafampadres', " & _
                "'tb_esp_psic_psicoanalisis', " & _
                "'tb_esp_quim_ambulatoria', " & _
                "'tb_esp_quim_controltx', " & _
                "'tb_esp_terapia_notas', " & _
                "'tb_esp_vac_vacunas', " & _
                "'tb_est_preguntas', " & _
                "'tb_explespesquema', " & _
                "'tb_explespesquema_ftp', " & _
                "'tb_exploracionfisicageneral', " & _
                "'tb_exploraciongenral', " & _
                "'tb_exploraciongenral_ftp', " & _
                "'tb_exploraciongenral_huella', " & _
                "'tb_fotosalergo', " & _
                "'tb_fotospadecimiento', " & _
                "'tb_fotospadecimiento_ftp', " & _
                "'tb_fotospadecimiento_ftp2', " & _
                "'tb_gineco_part_fcf', " & _
                "'tb_graficos', " & _
                "'tb_graficosobs', " & _
                "'tb_hoja_violencialesion', " & _
                "'tb_hoja_violencialesion_esquemas', " & _
                "'tb_hoja_violencialesion_esquemas_ftp', " & _
                "'tb_neo_reanimaciones', " & _
                "'tb_notamedica_defuncion', " & _
                "'tb_notamedica_egreso', " & _
                "'tb_notamedica_egresoutq', " & _
                "'tb_notamedica_hojainformes_detalle', " & _
                "'tb_notamedica_hojainformes_detalle_ftp', " & _
                "'tb_notamedica_hojainformes_huella', " & _
                "'tb_notamedica_ingreso', " & _
                "'tb_notamedica_ingreso_odonto', " & _
                "'tb_notamedica_interconsulta', " & _
                "'tb_notamedica_postanestesica', " & _
                "'tb_notamedica_postoperatoria', " & _
                "'tb_notamedica_postoperatoria_dxtx', " & _
                "'tb_notamedica_postoperatoria_ftp', " & _
                "'tb_notamedica_preanestesica', " & _
                "'tb_notamedica_preoperatoria', " & _
                "'tb_notamedica_preoperatoria_dx', " & _
                "'tb_notamedica_preoperatoria_ftp', " & _
                "'tb_notamedica_solicitudinterconsulta', " & _
                "'tb_notamedica_transanestesica', " & _
                "'tb_notamedica_transopertoria', " & _
                "'tb_notamedica_triagepediatrico_hnam', " & _
                "'tb_pacientediabetico', " & _
                "'tb_padecimiento', " & _
                "'tb_procedimiento', " & _
                "'tb_receta', " & _
                "'tb_recetaestudiolab', " & _
                "'tb_recetaestudiorx', " & _
                "'tb_recetalab', " & _
                "'tb_recetamedicina', " & _
                "'tb_recetamedicina_sp', " & _
                "'tb_recetarx', " & _
                "'tb_referencia', " & _
                "'tb_reslab', " & _
                "'tb_reslab_estudios', " & _
                "'tb_reslab_etiquetas', " & _
                "'tb_reslab_parametros', " & _
                "'tb_respiratoriasira', " & _
                "'tb_sigho', " & _
                "'tb_svs_recepcion', " & _
                "'tb_transsang_reacciones', " & _
                "'tb_transsang_solicitud', " & _
                "'tb_tratamiento', " & _
                "'tb_tratamientomed', " & _
                "'tb_ts_doctos', " & _
                "'tb_ts_doctos_ftp', " & _
                "'tb_ts_doctosfirma', " & _
                "'tb_ts_doctosfirma2', " & _
                "'tb_ts_doctosfirma_altavoluntaria', " & _
                "'tb_ts_doctosfirma_constancias', " & _
                "'tb_ts_doctosfirma_hosp', " & _
                "'tb_ts_doctosfirma_huella', " & _
                "'tb_ts_doctosfirma_ucin', " & _
                "'tb_ts_estudiosocioeconomico', " & _
                "'tb_ts_estudiosocioeconomico_ftp', " & _
                "'tb_urg_recepcion', " & _
                "'tb_videospadecimiento', " & _
                "'tb_videospadecimiento_ftp', " & _
                "'ttb_esp_end_graficos_ftp' "

        Return tablas

    End Function

    Private Function GetQuery_TablasAlmacen() As String

        Dim tablas As String = ""
        tablas = "'tb_almacen_bitacora', " & _
                "'tb_almacen_bitacora_detalle', " & _
                "'tb_almacen_cierre', " & _
                "'tb_almacen_cierre_detalle', " & _
                "'tb_almacen_existencias', " & _
                "'tb_almacen_existencias_fisico', " & _
                "'tb_almacen_existencias_lote', " & _
                "'tb_almacen_existencias_marca', " & _
                "'tb_almacen_existencias_series', " & _
                "'tb_almacen_existencias_series2', " & _
                "'tb_almacen_existencias_series2_qr', " & _
                "'tb_almacen_inventario', " & _
                "'tb_almacen_inventario_detalle', " & _
                "'tb_almacen_inventario_no_contados', " & _
                "'tb_almacen_stocks', " & _
                "'tb_almacen_ubicacion', " & _
                "'tb_materiales', " & _
                "'tb_materiales_categoria', " & _
                "'tb_materiales_codigobarras', " & _
                "'tb_materiales_comisionistas', " & _
                "'tb_materiales_equivalencias', " & _
                "'tb_materiales_fotos', " & _
                "'tb_materiales_ftp', " & _
                "'tb_materiales_historialcostos', " & _
                "'tb_materiales_monedero', " & _
                "'tb_materiales_org', " & _
                "'tb_materiales_paquetes', " & _
                "'tb_materiales_precios', " & _
                "'tb_materiales_promocion', " & _
                "'tb_materiales_remate', " & _
                "'tb_materiales_resp', " & _
                "'tb_materiales_ubicacion', " & _
                "'tb_movimientos_material', " & _
                "'tb_notasalida', " & _
                "'tb_notasalida_detalle', " & _
                "'tb_notasalida_empaquetado', " & _
                "'tb_recibos', " & _
                "'tb_recibos_compdigitales', " & _
                "'tb_recibos_detalle', " & _
                "'tb_recibos_detalle_checkin', " & _
                "'tb_recibosmaterial' "

        Return tablas


    End Function

    Private Function GetQuery_TablasEnlace() As String

        Dim tablas As String = ""
        tablas = "'tb_cirugiascontrol', " & _
                "'tb_citasingresos', " & _
                "'tb_paciente', " & _
                "'tb_paciente2', " & _
                "'tb_paciente_aux_ficha_ide', " & _
                "'tb_paciente_ftp' "

        Return tablas

    End Function

    Private Function GetQuery_TablasEstudios() As String

        Dim tablas As String = ""
        tablas = "'tb_estudiosapoyo', " & _
                "'tb_estudiosapoyo_recepcion', " & _
                "'tb_estudiosapoyodetalle', " & _
                "'tb_estudiosapoyodetalle_ppto', " & _
                "'tb_estudiosapoyores_url', " & _
                "'tb_estudiosapoyoresdicom', " & _
                "'tb_estudiosapoyoresdicom_ftp', " & _
                "'tb_estudiosapoyoreselectro', " & _
                "'tb_estudiosapoyoresescrito', " & _
                "'tb_estudiosapoyoresescrito_aux', " & _
                "'tb_estudiosapoyoresescrito_ftp', " & _
                "'tb_estudiosapoyoresimagen', " & _
                "'tb_estudiosapoyoresimagen_ftp', " & _
                "'tb_estudiosapoyoreslab', " & _
                "'tb_estudiosapoyoreslabexterno', " & _
                "'tb_estudiosapoyorespatologia', " & _
                "'tb_estudiosapoyorespdf', " & _
                "'tb_estudiosapoyoresvideo', " & _
                "'tb_estudioscitologicos', " & _
                "'tb_estudiosgabinete' "

        Return tablas

    End Function


    Private Sub ExportarDataToHostingTablasEnlace()
        If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return

        Try

            'Dim random As New Random() ' Crea una instancia de la clase Random
            'Dim randomNumber As Integer = random.Next(3000, 5000) ' Genera un número aleatorio entre 1 y 9 (inclusive)
            'Threading.Thread.Sleep(randomNumber)
            Dim limittext As String = Volatile.Read(limiteRegistrosExportacion).ToString(System.Globalization.CultureInfo.InvariantCulture)

            Dim tb_his_replica_local As DataTable
            tb_his_replica_local = tb_Recordset_MySQL_local("Select * from his_replica " & _
                                                                 "WHERE " & _
                                                                 "tabla_afectada IN (" & _
                                                                 "" & GetQuery_TablasEnlace() & "" & _
                                                                 ") and " & _
                                                                 "sinc = 1 " & _
                                                                 "order by id LIMIT " & limittext & "")

            Dim tb_temp_insert As DataTable
            If tb_his_replica_local.Rows.Count = 0 Then
                Update_Central("fchactual", _
                               "fchActual = current_timestamp", _
                               "Id", 1)
                Exit Sub
            End If

            Dim campo_llave As String = ""
            Dim campo_llave_value_id As Integer = 0
            Dim fecha_str As String = ""
            Dim campo_nombre As String = ""

            Try
                Me.ProgressBarX1.Minimum = 0
                Me.ProgressBarX1.Maximum = tb_his_replica_local.Rows.Count
                Me.ProgressBarX1.Text = "0 de " & tb_his_replica_local.Rows.Count
            Catch ex2 As Exception
            End Try

            Dim set_value_row As String = ""

            For i As Integer = 0 To tb_his_replica_local.Rows.Count - 1
                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return


                Dim table_name As String = tb_his_replica_local.Rows(i).Item("tabla_afectada").ToString

                Dim set_value As String = ""

                If tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "INSERT" Then

                    Dim tb_campo_llave As DataTable
                    tb_campo_llave = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                    campo_llave = tb_campo_llave.Rows(0).Item("Field").ToString
                    campo_llave_value_id = tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString
                    Dim lecturaCompleta As Boolean
                    tb_temp_insert = tb_Recordset_MySQL_local("Select * from " & table_name & " where " & campo_llave & " = " & campo_llave_value_id & "",
                                                                 lecturaCompleta:=lecturaCompleta)

                    Dim archivos As New Dictionary(Of String, Byte())()
                    If tb_temp_insert.Rows.Count = 1 Then

                        Dim tb_campos As DataTable
                        tb_campos = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & ";")
                        For col As Integer = 0 To tb_campos.Rows.Count - 1

                            campo_nombre = tb_campos.Rows(col).Item("Field").ToString

                            Dim tipo As String = ""
                            tipo = tb_campos.Rows(col).Item("Type")
                            Dim texto_buscar As String = tipo
                            If texto_buscar.ToLower().Contains("int") Then
                                tipo = "int"
                            End If

                            If tipo = "date" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "datetime" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd HH:mm:ss") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "longblob" Then
                                If Not tb_temp_insert.Rows(0).IsNull(col) Then
                                    archivos.Add(campo_nombre, DirectCast(tb_temp_insert.Rows(0).Item(col), Byte()))
                                End If

                            ElseIf tipo = "int" Then
                                Dim campo_int As String = ""
                                Try
                                    If tb_temp_insert.Rows(0).Item(col).ToString = "" Then
                                        campo_int = "null"
                                    Else
                                        campo_int = tb_temp_insert.Rows(0).Item(col).ToString
                                    End If
                                Catch ex As Exception
                                    campo_int = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & campo_int & ", "

                            Else

                                set_value_row = ""
                                set_value_row = tb_temp_insert.Rows(0).Item(col).ToString
                                set_value_row = set_value_row.Replace("'", "\'")
                                set_value = set_value & " " & campo_nombre & " = '" & set_value_row & "', "
                            End If

                        Next

                        Dim caracterARemover As Char = " "
                        set_value = set_value.TrimEnd(New Char() {caracterARemover})

                        Dim caracterARemover_coma As Char = ","
                        set_value = set_value.TrimEnd(New Char() {caracterARemover_coma})

                    End If

                    If CompletarAltaReplica(table_name, campo_llave, campo_llave_value_id, set_value, tb_temp_insert, archivos,
                                           tb_his_replica_local.Rows(i), lecturaCompleta, AddressOf Update_local,
                                           AddressOf Insert_Central, AddressOf tb_Recordset_MySQL_Central, AddressOf Update_FotoSistema_Central, AddressOf Update_Central) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                        Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                    End If


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "UPDATE" Then

                    Using esquema As DataTable = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                        campo_llave = If(esquema.Rows.Count = 1, esquema.Rows(0).Item("Field").ToString(), "")
                    End Using
                    Dim idActual As Long
                    If String.IsNullOrEmpty(campo_llave) OrElse Not Long.TryParse(tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString(), idActual) Then
                        AgregarLog(100, "Réplica: no se pudo leer la llave local de " & table_name & ". El UPDATE sigue pendiente.")
                        Continue For
                    End If

                    Dim lecturaCompleta As Boolean
                    Using datosLocales As DataTable = tb_Recordset_MySQL_local("SELECT * FROM " & table_name & " WHERE " & campo_llave & " = " & idActual.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                                  lecturaCompleta:=lecturaCompleta)
                        If CompletarActualizacionReplica(table_name, campo_llave, idActual, datosLocales, tb_his_replica_local.Rows(i), lecturaCompleta,
                                                           AddressOf tb_Recordset_MySQL_Central, AddressOf Update_local, AddressOf Update_Central) Then
                            Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                            Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                        End If
                    End Using


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "DELETE" Then

                    If ProcesarBorradoReplica(table_name, tb_his_replica_local.Rows(i),
                                             Function(sql) tb_Recordset_MySQL_local(sql),
                                             Function(sql, clave) tb_Recordset_MySQL_Central(sql, clave),
                                             AddressOf Delete_Central,
                                             Function(sql, parametros) Update_local(sql, parametros, True)) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                    End If

                End If

                Try
                    If ProgressBarX1.InvokeRequired Then
                        ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1)
                        ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Text = Me.ProgressBarX1.Value & " de " & tb_his_replica_local.Rows.Count)
                    Else
                        Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1
                        Me.ProgressBarX1.Text = Me.ProgressBarX1.Value & " de " & tb_his_replica_local.Rows.Count
                    End If
                Catch ex2 As Exception
                End Try

            Next


            '== Eliminar Cargados === 
            LimpiarReplicaProcesada(cx_MySQL_local, GetQuery_TablasEnlace())
            '== Eliminar Cargados === 

            Try
                If ProgressBarX1.InvokeRequired Then
                    ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Value = 0)
                Else
                    Me.ProgressBarX1.Value = 0
                End If
            Catch ex2 As Exception
            End Try



        Catch ex As Exception
            AgregarLog(500, "Error desconocido en ExportarDataToHosting TABLAS ENCLACE: " & ex.Message)
            'Me.lstLog.Items.Add(Calcula_FechaActual)
            'Me.lstLog.Items(lstLog.Items.Count - 1).SubItems.Add("Error desconocido en Exportar Data: " & ex.Message)
        End Try

    End Sub

    Private Sub ExportarDataToHostingTablasEstudios()
        If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return

        Try

            'Dim random As New Random() ' Crea una instancia de la clase Random
            'Dim randomNumber As Integer = random.Next(3000, 5000) ' Genera un número aleatorio entre 1 y 9 (inclusive)
            'Threading.Thread.Sleep(randomNumber)
            Dim limittext As String = Volatile.Read(limiteRegistrosExportacion).ToString(System.Globalization.CultureInfo.InvariantCulture)

            Dim tb_his_replica_local As DataTable
            tb_his_replica_local = tb_Recordset_MySQL_local("Select * from his_replica " & _
                                                                 "WHERE " & _
                                                                 "tabla_afectada IN (" & _
                                                                 "" & GetQuery_TablasEstudios() & "" & _
                                                                 ") and " & _
                                                                 "sinc = 1 " & _
                                                                 "order by id LIMIT " & limittext & "")

            Dim tb_temp_insert As DataTable
            If tb_his_replica_local.Rows.Count = 0 Then
                Update_Central("fchactual", _
                               "fchActual = current_timestamp", _
                               "Id", 1)
                Exit Sub
            End If

            Dim campo_llave As String = ""
            Dim campo_llave_value_id As Integer = 0
            Dim fecha_str As String = ""
            Dim campo_nombre As String = ""

            Try
                Me.ProgressBarX1.Minimum = 0
                Me.ProgressBarX1.Maximum = tb_his_replica_local.Rows.Count
                Me.ProgressBarX1.Text = "0 de " & tb_his_replica_local.Rows.Count
            Catch ex2 As Exception
            End Try

            Dim set_value_row As String = ""

            For i As Integer = 0 To tb_his_replica_local.Rows.Count - 1
                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return


                Dim table_name As String = tb_his_replica_local.Rows(i).Item("tabla_afectada").ToString

                Dim set_value As String = ""

                If tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "INSERT" Then

                    Dim tb_campo_llave As DataTable
                    tb_campo_llave = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                    campo_llave = tb_campo_llave.Rows(0).Item("Field").ToString
                    campo_llave_value_id = tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString
                    Dim lecturaCompleta As Boolean
                    tb_temp_insert = tb_Recordset_MySQL_local("Select * from " & table_name & " where " & campo_llave & " = " & campo_llave_value_id & "",
                                                                 lecturaCompleta:=lecturaCompleta)

                    Dim archivos As New Dictionary(Of String, Byte())()
                    If tb_temp_insert.Rows.Count = 1 Then

                        Dim tb_campos As DataTable
                        tb_campos = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & ";")
                        For col As Integer = 0 To tb_campos.Rows.Count - 1

                            campo_nombre = tb_campos.Rows(col).Item("Field").ToString

                            Dim tipo As String = ""
                            tipo = tb_campos.Rows(col).Item("Type")
                            Dim texto_buscar As String = tipo
                            If texto_buscar.ToLower().Contains("int") Then
                                tipo = "int"
                            End If

                            If tipo = "date" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "datetime" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd HH:mm:ss") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "longblob" Then
                                If Not tb_temp_insert.Rows(0).IsNull(col) Then
                                    archivos.Add(campo_nombre, DirectCast(tb_temp_insert.Rows(0).Item(col), Byte()))
                                End If

                            ElseIf tipo = "int" Then
                                Dim campo_int As String = ""
                                Try
                                    If tb_temp_insert.Rows(0).Item(col).ToString = "" Then
                                        campo_int = "null"
                                    Else
                                        campo_int = tb_temp_insert.Rows(0).Item(col).ToString
                                    End If
                                Catch ex As Exception
                                    campo_int = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & campo_int & ", "

                            Else

                                set_value_row = ""
                                set_value_row = tb_temp_insert.Rows(0).Item(col).ToString
                                set_value_row = set_value_row.Replace("'", "\'")
                                set_value = set_value & " " & campo_nombre & " = '" & set_value_row & "', "
                            End If

                        Next

                        Dim caracterARemover As Char = " "
                        set_value = set_value.TrimEnd(New Char() {caracterARemover})

                        Dim caracterARemover_coma As Char = ","
                        set_value = set_value.TrimEnd(New Char() {caracterARemover_coma})

                    End If

                    If CompletarAltaReplica(table_name, campo_llave, campo_llave_value_id, set_value, tb_temp_insert, archivos,
                                           tb_his_replica_local.Rows(i), lecturaCompleta, AddressOf Update_local,
                                           AddressOf Insert_Central, AddressOf tb_Recordset_MySQL_Central, AddressOf Update_FotoSistema_Central, AddressOf Update_Central) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                        Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                    End If


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "UPDATE" Then

                    Using esquema As DataTable = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                        campo_llave = If(esquema.Rows.Count = 1, esquema.Rows(0).Item("Field").ToString(), "")
                    End Using
                    Dim idActual As Long
                    If String.IsNullOrEmpty(campo_llave) OrElse Not Long.TryParse(tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString(), idActual) Then
                        AgregarLog(100, "Réplica: no se pudo leer la llave local de " & table_name & ". El UPDATE sigue pendiente.")
                        Continue For
                    End If

                    Dim lecturaCompleta As Boolean
                    Using datosLocales As DataTable = tb_Recordset_MySQL_local("SELECT * FROM " & table_name & " WHERE " & campo_llave & " = " & idActual.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                                  lecturaCompleta:=lecturaCompleta)
                        If CompletarActualizacionReplica(table_name, campo_llave, idActual, datosLocales, tb_his_replica_local.Rows(i), lecturaCompleta,
                                                           AddressOf tb_Recordset_MySQL_Central, AddressOf Update_local, AddressOf Update_Central) Then
                            Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                            Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                        End If
                    End Using


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "DELETE" Then

                    If ProcesarBorradoReplica(table_name, tb_his_replica_local.Rows(i),
                                             Function(sql) tb_Recordset_MySQL_local(sql),
                                             Function(sql, clave) tb_Recordset_MySQL_Central(sql, clave),
                                             AddressOf Delete_Central,
                                             Function(sql, parametros) Update_local(sql, parametros, True)) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                    End If

                End If

                Try
                    Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1
                    Me.ProgressBarX1.Text = Me.ProgressBarX1.Value & " de " & tb_his_replica_local.Rows.Count
                Catch ex2 As Exception
                End Try

            Next

            '== Eliminar Cargados === 
            LimpiarReplicaProcesada(cx_MySQL_local, GetQuery_TablasEstudios())
            '== Eliminar Cargados === 

            Try
                If ProgressBarX1.InvokeRequired Then
                    ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Value = 0)
                Else
                    Me.ProgressBarX1.Value = 0
                End If
            Catch ex2 As Exception
            End Try



        Catch ex As Exception
            AgregarLog(500, "Error desconocido en ExportarDataToHosting TABLAS ESTUDIOS: " & ex.Message)
            'Me.lstLog.Items.Add(Calcula_FechaActual)
            'Me.lstLog.Items(lstLog.Items.Count - 1).SubItems.Add("Error desconocido en Exportar Data: " & ex.Message)
        End Try

    End Sub

    Private Sub ExportarDataToHostingExpediente()
        If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return

        Try

            'Dim random As New Random() ' Crea una instancia de la clase Random
            'Dim randomNumber As Integer = random.Next(3000, 5000) ' Genera un número aleatorio entre 1 y 9 (inclusive)
            'Threading.Thread.Sleep(randomNumber)
            Dim limittext As String = Volatile.Read(limiteRegistrosExportacion).ToString(System.Globalization.CultureInfo.InvariantCulture)

            Dim tb_his_replica_local As DataTable
            tb_his_replica_local = tb_Recordset_MySQL_local("Select * from his_replica " & _
                                                                 "WHERE " & _
                                                                 "tabla_afectada IN (" & _
                                                                 "" & GetQuery_TablasMedicas() & "" & _
                                                                 ") and " & _
                                                                 "sinc = 1 " & _
                                                                 "order by id LIMIT " & limittext & "")

            Dim tb_temp_insert As DataTable
            If tb_his_replica_local.Rows.Count = 0 Then
                Update_Central("fchactual", _
                               "fchActual = current_timestamp", _
                               "Id", 1)
                Exit Sub
            End If

            Dim campo_llave As String = ""
            Dim campo_llave_value_id As Integer = 0
            Dim fecha_str As String = ""
            Dim campo_nombre As String = ""

            Try
                Me.ProgressBarX1.Minimum = 0
                Me.ProgressBarX1.Maximum = tb_his_replica_local.Rows.Count
                Me.ProgressBarX1.Text = "0 de " & tb_his_replica_local.Rows.Count
            Catch ex2 As Exception
            End Try

            Dim set_value_row As String = ""

            For i As Integer = 0 To tb_his_replica_local.Rows.Count - 1
                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return


                Dim table_name As String = tb_his_replica_local.Rows(i).Item("tabla_afectada").ToString

                Dim set_value As String = ""

                If tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "INSERT" Then

                    Dim tb_campo_llave As DataTable
                    tb_campo_llave = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                    campo_llave = tb_campo_llave.Rows(0).Item("Field").ToString
                    campo_llave_value_id = tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString
                    Dim lecturaCompleta As Boolean
                    tb_temp_insert = tb_Recordset_MySQL_local("Select * from " & table_name & " where " & campo_llave & " = " & campo_llave_value_id & "",
                                                                 lecturaCompleta:=lecturaCompleta)

                    Dim archivos As New Dictionary(Of String, Byte())()
                    If tb_temp_insert.Rows.Count = 1 Then

                        Dim tb_campos As DataTable
                        tb_campos = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & ";")
                        For col As Integer = 0 To tb_campos.Rows.Count - 1

                            campo_nombre = tb_campos.Rows(col).Item("Field").ToString

                            Dim tipo As String = ""
                            tipo = tb_campos.Rows(col).Item("Type")
                            Dim texto_buscar As String = tipo
                            If texto_buscar.ToLower().Contains("int") Then
                                tipo = "int"
                            End If

                            If tipo = "date" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "datetime" Then
                                Try
                                    fecha_str = "'" & Format(CDate(tb_temp_insert.Rows(0).Item(col).ToString), "yyyy-MM-dd HH:mm:ss") & "'"
                                Catch ex As Exception
                                    fecha_str = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & fecha_str & ", "

                            ElseIf tipo = "longblob" Then
                                If Not tb_temp_insert.Rows(0).IsNull(col) Then
                                    archivos.Add(campo_nombre, DirectCast(tb_temp_insert.Rows(0).Item(col), Byte()))
                                End If

                            ElseIf tipo = "int" Then
                                Dim campo_int As String = ""
                                Try
                                    If tb_temp_insert.Rows(0).Item(col).ToString = "" Then
                                        campo_int = "null"
                                    Else
                                        campo_int = tb_temp_insert.Rows(0).Item(col).ToString
                                    End If
                                Catch ex As Exception
                                    campo_int = "null"
                                End Try
                                set_value = set_value & " " & campo_nombre & " = " & campo_int & ", "

                            Else

                                set_value_row = ""
                                set_value_row = tb_temp_insert.Rows(0).Item(col).ToString
                                set_value_row = set_value_row.Replace("'", "\'")
                                set_value = set_value & " " & campo_nombre & " = '" & set_value_row & "', "
                            End If

                        Next

                        Dim caracterARemover As Char = " "
                        set_value = set_value.TrimEnd(New Char() {caracterARemover})

                        Dim caracterARemover_coma As Char = ","
                        set_value = set_value.TrimEnd(New Char() {caracterARemover_coma})

                    End If

                    If CompletarAltaReplica(table_name, campo_llave, campo_llave_value_id, set_value, tb_temp_insert, archivos,
                                           tb_his_replica_local.Rows(i), lecturaCompleta, AddressOf Update_local,
                                           AddressOf Insert_Central, AddressOf tb_Recordset_MySQL_Central, AddressOf Update_FotoSistema_Central, AddressOf Update_Central) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                        Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                    End If


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "UPDATE" Then

                    Using esquema As DataTable = tb_Recordset_MySQL_local("SHOW COLUMNS FROM " & table_name & " WHERE Extra = 'auto_increment';")
                        campo_llave = If(esquema.Rows.Count = 1, esquema.Rows(0).Item("Field").ToString(), "")
                    End Using
                    Dim idActual As Long
                    If String.IsNullOrEmpty(campo_llave) OrElse Not Long.TryParse(tb_his_replica_local.Rows(i).Item("id_tabla_afectada").ToString(), idActual) Then
                        AgregarLog(100, "Réplica: no se pudo leer la llave local de " & table_name & ". El UPDATE sigue pendiente.")
                        Continue For
                    End If

                    Dim lecturaCompleta As Boolean
                    Using datosLocales As DataTable = tb_Recordset_MySQL_local("SELECT * FROM " & table_name & " WHERE " & campo_llave & " = " & idActual.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                                                  lecturaCompleta:=lecturaCompleta)
                        If CompletarActualizacionReplica(table_name, campo_llave, idActual, datosLocales, tb_his_replica_local.Rows(i), lecturaCompleta,
                                                           AddressOf tb_Recordset_MySQL_Central, AddressOf Update_local, AddressOf Update_Central) Then
                            Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                            Update_local("his_replica", "sinc = 0", "id", tb_his_replica_local.Rows(i).Item("id").ToString)
                        End If
                    End Using


                ElseIf tb_his_replica_local.Rows(i).Item("tipo_operacion").ToString = "DELETE" Then

                    If ProcesarBorradoReplica(table_name, tb_his_replica_local.Rows(i),
                                             Function(sql) tb_Recordset_MySQL_local(sql),
                                             Function(sql, clave) tb_Recordset_MySQL_Central(sql, clave),
                                             AddressOf Delete_Central,
                                             Function(sql, parametros) Update_local(sql, parametros, True)) Then
                        Update_Central("fchactual", "fchActual = current_timestamp", "Id", 1)
                    End If

                End If

                Try
                    If ProgressBarX1.InvokeRequired Then
                        ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1)
                        ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Text = Me.ProgressBarX1.Value & " de " & tb_his_replica_local.Rows.Count)
                    Else
                        Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1
                        Me.ProgressBarX1.Text = Me.ProgressBarX1.Value & " de " & tb_his_replica_local.Rows.Count
                    End If
                Catch ex2 As Exception
                End Try

            Next

            '== Eliminar Cargados === 
            LimpiarReplicaProcesada(cx_MySQL_local, GetQuery_TablasMedicas())
            '== Eliminar Cargados === 

            Try
                If ProgressBarX1.InvokeRequired Then
                    ProgressBarX1.Invoke(Sub() Me.ProgressBarX1.Value = 0)
                Else
                    Me.ProgressBarX1.Value = 0
                End If
            Catch ex2 As Exception
            End Try



        Catch ex As Exception
            AgregarLog(500, "Error desconocido en ExportarDataToHosting TABLAS MEDICAS: " & ex.Message)
        End Try

    End Sub


    Private Function ProcesarBorradoReplica(ByVal tabla As String, ByVal movimiento As DataRow,
                                            ByVal consultarLocal As Func(Of String, DataTable),
                                            ByVal consultarPortal As Func(Of String, Object, DataTable),
                                            ByVal borrarPortal As Func(Of String, Object, Boolean),
                                            ByVal actualizarCola As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        Dim idFila As Long
        Dim idMovimiento As Long
        Dim referencia As String = tabla & ", movimiento " & movimiento("id").ToString() & ". Sigue pendiente."
        If Not Long.TryParse(movimiento("id_tabla_afectada").ToString(), idFila) OrElse idFila <= 0 OrElse
           Not Long.TryParse(movimiento("id").ToString(), idMovimiento) OrElse idMovimiento <= 0 Then
            AgregarLog(100, "Réplica: identidad inválida para DELETE de " & referencia)
            Return False
        End If

        Dim tablaSql As String = "`" & tabla.Replace("`", "``") & "`"
        Dim campoId As String
        Dim usaGuid As Boolean
        Using esquema As DataTable = consultarLocal("SHOW COLUMNS FROM " & tablaSql)
            Dim autoincrementos = esquema.Rows.Cast(Of DataRow)().Where(Function(c) c("Extra").ToString().IndexOf("auto_increment", StringComparison.OrdinalIgnoreCase) >= 0).ToArray()
            Dim llaves = If(autoincrementos.Length > 0, autoincrementos,
                           esquema.Rows.Cast(Of DataRow)().Where(Function(c) c("Key").ToString() = "PRI").ToArray())
            If llaves.Length <> 1 Then
                AgregarLog(100, "Réplica: no se pudo identificar la llave para DELETE de " & referencia)
                Return False
            End If
            campoId = llaves(0)("Field").ToString()
            usaGuid = esquema.Rows.Cast(Of DataRow)().Any(Function(c) String.Equals(c("Field").ToString(), "guid_system", StringComparison.OrdinalIgnoreCase)) OrElse
                      String.Equals(tabla, "tb_servicios_sistemas", StringComparison.OrdinalIgnoreCase) OrElse
                      String.Equals(tabla, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase)
        End Using

        Dim clavePortal As Object = idFila
        Dim campoPortal As String = campoId
        Dim filtroIdentidadCola As String = ""
        If usaGuid Then
            clavePortal = If(movimiento.Table.Columns.Contains("guid_system"), movimiento("guid_system"), DBNull.Value)
            Dim binario As Byte() = TryCast(clavePortal, Byte())
            If IsDBNull(clavePortal) OrElse If(binario Is Nothing, String.IsNullOrWhiteSpace(clavePortal.ToString()), binario.Length = 0) Then
                Dim primerAviso As Boolean
                SyncLock borradosSinGuidAvisados
                    primerAviso = borradosSinGuidAvisados.Add(movimiento("id").ToString())
                End SyncLock
                If primerAviso Then AgregarLog(100, "Réplica: falta guid_system para el DELETE de " & referencia)
                Return False
            End If
            campoPortal = "guid_system"
            filtroIdentidadCola = " AND r.guid_system = @clave"
        End If

        Dim campoIdSql As String = "`" & campoId.Replace("`", "``") & "`"
        Dim filtroLocal As String = " FROM " & tablaSql & " WHERE " & campoIdSql & " = "
        Using local As DataTable = consultarLocal("SELECT COUNT(*)" & filtroLocal & idFila.ToString(System.Globalization.CultureInfo.InvariantCulture))
            If local.Rows.Count <> 1 OrElse local.Rows(0)(0).ToString() <> "0" Then
                AgregarLog(100, "Réplica: no se confirmó la ausencia local para DELETE de " & referencia)
                Return False
            End If
        End Using

        Dim destino As String = " FROM " & tablaSql & " WHERE `" & campoPortal.Replace("`", "``") & "` = "
        If Not borrarPortal("DELETE" & destino & "@clave", clavePortal) Then
            AgregarLog(100, "Réplica: falló el DELETE en el portal de " & referencia)
            Return False
        End If
        Using portal As DataTable = consultarPortal("SELECT COUNT(*)" & destino & "@guid", clavePortal)
            If portal Is Nothing OrElse portal.Rows.Count <> 1 OrElse portal.Rows(0)(0).ToString() <> "0" Then
                AgregarLog(100, "Réplica: no se confirmó la ausencia en el portal después del DELETE de " & referencia)
                Return False
            End If
        End Using

        ' Confirma el DELETE y cierra únicamente las altas y actualizaciones anteriores de la misma identidad.
        Dim parametros As New Dictionary(Of String, Object) From {
            {"@idMovimiento", idMovimiento}, {"@tabla", tabla}, {"@idFila", idFila}
        }
        If usaGuid Then parametros.Add("@clave", clavePortal)
        Dim sql As String = "UPDATE his_replica r SET r.sinc = 0 WHERE r.sinc = 1 " &
                            "AND r.tabla_afectada = @tabla AND r.id_tabla_afectada = @idFila" & filtroIdentidadCola &
                            " AND ((r.id = @idMovimiento AND r.tipo_operacion = 'DELETE') " &
                            "OR (r.id < @idMovimiento AND r.tipo_operacion IN ('INSERT','UPDATE'))) " &
                            "AND NOT EXISTS (SELECT 1" & filtroLocal & "@idFila)"
        If Not actualizarCola(sql, parametros) Then
            AgregarLog(100, "Réplica: no se cerró el movimiento DELETE de " & referencia)
            Return False
        End If
        Return True
    End Function

    Private Function CerrarReplicaFilaEliminada(ByVal tabla As String, ByVal campoId As String, ByVal idLocal As String,
                                               ByVal datosLocales As DataTable, ByVal movimiento As DataRow,
                                               ByVal lecturaCompleta As Boolean,
                                               ByVal consultar As Func(Of String, Object, DataTable),
                                               ByVal actualizarLocal As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        If Not lecturaCompleta OrElse datosLocales.Rows.Count <> 0 OrElse String.IsNullOrEmpty(campoId) Then Return False

        Dim idFila As Long
        Dim idMovimiento As Long
        If Not Long.TryParse(idLocal, idFila) OrElse Not Long.TryParse(movimiento("id").ToString(), idMovimiento) Then Return False

        Dim clavePortal As Object = idFila
        Dim campoPortal As String = campoId
        If datosLocales.Columns.Contains("guid_system") OrElse
           String.Equals(tabla, "tb_servicios_sistemas", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(tabla, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase) Then
            ' Un ID local no identifica una fila que pudo sincronizarse con otro ID en el portal.
            If Not movimiento.Table.Columns.Contains("guid_system") OrElse movimiento.IsNull("guid_system") Then Return False
            clavePortal = movimiento("guid_system")
            Dim guidBinario As Byte() = TryCast(clavePortal, Byte())
            If If(guidBinario Is Nothing, String.IsNullOrWhiteSpace(clavePortal.ToString()), guidBinario.Length = 0) Then Return False
            campoPortal = "guid_system"
        End If

        Dim tablaSql As String = "`" & tabla.Replace("`", "``") & "`"
        Dim campoIdSql As String = "`" & campoId.Replace("`", "``") & "`"
        Dim campoPortalSql As String = "`" & campoPortal.Replace("`", "``") & "`"
        ' COUNT(*) devuelve una fila incluso cuando la fila buscada no existe.
        Using portal As DataTable = consultar("SELECT COUNT(*) FROM " & tablaSql & " WHERE " & campoPortalSql & " = @guid", clavePortal)
            Dim cantidad As Long
            If portal Is Nothing OrElse portal.Rows.Count <> 1 OrElse Not Long.TryParse(portal.Rows(0)(0).ToString(), cantidad) OrElse cantidad <> 0 Then Return False
        End Using

        ' Volver a verificar la ausencia local al cerrar el movimiento, por si la fila se recreó.
        Dim sql As String = "UPDATE his_replica r SET r.sinc = 0 " &
            "WHERE r.id = @idMovimiento AND r.tabla_afectada = @tabla " &
            "AND r.id_tabla_afectada = @idFila AND r.tipo_operacion IN ('INSERT', 'UPDATE') AND r.sinc = 1 " &
            "AND NOT EXISTS (SELECT 1 FROM " & tablaSql & " d WHERE d." & campoIdSql & " = @idFila)"
        Return actualizarLocal(sql, New Dictionary(Of String, Object) From {
            {"@idMovimiento", idMovimiento}, {"@tabla", tabla}, {"@idFila", idFila}})
    End Function

    Private Function ResolverServicioDelDetalle(ByVal detalle As DataRow) As Boolean
        Dim idServicioLocal As Long
        If detalle.Table.Columns.Contains("servicio_id") AndAlso Long.TryParse(detalle("servicio_id").ToString(), idServicioLocal) AndAlso idServicioLocal > 0 Then
            Using servicioLocal As DataTable = tb_Recordset_MySQL_localAsync("SELECT guid_system FROM tb_servicios_sistemas WHERE id = @idServicio", idServicioLocal)
                If servicioLocal.Rows.Count = 1 AndAlso Not String.IsNullOrWhiteSpace(servicioLocal.Rows(0)("guid_system").ToString()) Then
                    Using servicioPortal As DataTable = tb_Recordset_MySQL_CentralAsync("SELECT id FROM tb_servicios_sistemas WHERE guid_system = @guid", servicioLocal.Rows(0)("guid_system"))
                        If servicioPortal IsNot Nothing AndAlso servicioPortal.Rows.Count = 1 Then
                            ' Solo se modifica la copia en memoria que se enviará al portal.
                            detalle("servicio_id") = servicioPortal.Rows(0)("id")
                            Return True
                        End If
                    End Using
                End If
            End Using
        End If
        AgregarLog(100, "Réplica: no se pudo identificar el servicio principal del detalle local " & detalle("id").ToString() & ". Sigue pendiente.")
        Return False
    End Function

    Private Function PrepararActualizacionDocumento(ByVal tabla As String, ByVal fila As DataRow) As Boolean
        Dim esDocumento As Boolean = String.Equals(tabla, "tb_ts_doctos", StringComparison.OrdinalIgnoreCase)
        Dim idDocumento As Long
        If Not Long.TryParse(fila(If(esDocumento, "Id", "idDocto")).ToString(), idDocumento) OrElse idDocumento <= 0 Then Return False

        Dim lecturaCompleta As Boolean
        If esDocumento Then
            Using referencias As DataTable = tb_Recordset_MySQL_local(
                "SELECT * FROM tb_ts_doctos_ftp WHERE idDocto = @clave ORDER BY Id", idDocumento, lecturaCompleta)
                If Not lecturaCompleta Then Return False
                Dim faltantes As List(Of DataRow)
                Using referenciasPortal As DataTable = tb_Recordset_MySQL_Central(
                    "SELECT Id FROM tb_ts_doctos_ftp WHERE idDocto = @guid", idDocumento)
                    If referenciasPortal Is Nothing OrElse Not referenciasPortal.Columns.Contains("Id") Then Return False
                    Dim idsPortal As New HashSet(Of Long)(referenciasPortal.Rows.Cast(Of DataRow)().
                        Select(Function(referencia) Convert.ToInt64(referencia("Id"))))
                    faltantes = referencias.Rows.Cast(Of DataRow)().
                        Where(Function(referencia) Not idsPortal.Contains(Convert.ToInt64(referencia("Id")))).ToList()
                End Using
                If Not AsegurarFilaDocumentoPortal("tb_ts_doctos", fila, referencias.Rows.Count > 0,
                                                   validarIdentidad:=faltantes.Count > 0) Then Return False
                For Each referencia As DataRow In faltantes
                    If Not AsegurarFilaDocumentoPortal("tb_ts_doctos_ftp", referencia, True) Then Return False
                Next
                Return True
            End Using
        End If

        Using documentos As DataTable = tb_Recordset_MySQL_local(
            "SELECT * FROM tb_ts_doctos WHERE Id = @clave", idDocumento, lecturaCompleta)
            Return lecturaCompleta AndAlso documentos.Rows.Count = 1 AndAlso
                   AsegurarFilaDocumentoPortal("tb_ts_doctos", documentos.Rows(0), True) AndAlso
                   AsegurarFilaDocumentoPortal("tb_ts_doctos_ftp", fila, True)
        End Using
    End Function

    Private Function AsegurarFilaDocumentoPortal(ByVal tabla As String, ByVal fila As DataRow, ByVal permitirAlta As Boolean,
                                                  Optional ByVal validarIdentidad As Boolean = True) As Boolean
        Dim id As Long
        If Not Long.TryParse(fila("Id").ToString(), id) OrElse id <= 0 Then Return False

        Dim identidad As String() = If(tabla = "tb_ts_doctos",
            New String() {"ccvepaciente", "iNumExpediente", "clues"}, New String() {"idDocto"})
        Dim filtro As String = " FROM " & tabla & " WHERE Id = @guid"
        Using portal As DataTable = tb_Recordset_MySQL_Central("SELECT Id, " & String.Join(", ", identidad) & filtro, id)
            ' Un resultado sin columnas indica que la consulta no se completó.
            If portal Is Nothing OrElse portal.Columns.Count <> identidad.Length + 1 OrElse portal.Rows.Count > 1 Then Return False
            If portal.Rows.Count = 1 Then
                ' Una clave ocupada por otro expediente o documento requiere revisión.
                Return Not validarIdentidad OrElse identidad.All(Function(campo) Object.Equals(fila(campo), portal.Rows(0)(campo)))
            End If
        End Using
        If Not permitirAlta Then Return False

        Dim asignaciones As New List(Of String)()
        Dim parametros As New Dictionary(Of String, Object)()
        For Each columna As DataColumn In fila.Table.Columns
            Dim parametro As String = "@valor" & parametros.Count.ToString()
            asignaciones.Add("`" & columna.ColumnName.Replace("`", "``") & "` = " & parametro)
            parametros.Add(parametro, fila(columna))
        Next
        ' El INSERT explícito conserva la clave local y evita sobrescribir una fila creada en paralelo.
        If Not Update_Central("INSERT INTO " & tabla & " SET " & String.Join(", ", asignaciones), parametros) Then Return False

        Using portal As DataTable = tb_Recordset_MySQL_Central("SELECT *" & filtro, id)
            If portal Is Nothing OrElse portal.Rows.Count <> 1 Then Return False
            For Each columna As DataColumn In fila.Table.Columns
                If Not portal.Columns.Contains(columna.ColumnName) Then Return False
                Dim original As Object = fila(columna)
                Dim copia As Object = portal.Rows(0)(columna.ColumnName)
                Dim originalBinario As Byte() = TryCast(original, Byte())
                If originalBinario Is Nothing Then
                    If Not Object.Equals(original, copia) Then Return False
                Else
                    Dim copiaBinaria As Byte() = TryCast(copia, Byte())
                    If copiaBinaria Is Nothing OrElse Not originalBinario.SequenceEqual(copiaBinaria) Then Return False
                End If
            Next
        End Using
        Return True
    End Function

    Private Shared Function CamposIdentidadReplica(ByVal tabla As String) As String()
        Select Case tabla.ToLowerInvariant()
            Case "tb_ticketsec_detalle"
                Return {"icveticketec", "cNumTicketEC", "ccvematerial", "fchregistro"}
            Case "tb_urg_recepcion"
                Return {"ccvepaciente", "fchHoraRecepcion"}
            Case "tb_almacen_existencias_lote"
                Return {"ccvematerial", "ccvealmacen", "cNumLote"}
            Case "tb_almacen_existencias"
                Return {"ccvematerial", "ccvealmacen"}
            Case Else
                Return Nothing
        End Select
    End Function

    Private Shared Function CoincidenCamposReplica(ByVal origen As DataRow, ByVal destino As DataRow, ByVal campos As IEnumerable(Of String)) As Boolean
        For Each campo As String In campos
            If Not origen.Table.Columns.Contains(campo) OrElse Not destino.Table.Columns.Contains(campo) Then Return False
            Dim valor As Object = origen(campo)
            Dim binario As Byte() = TryCast(valor, Byte())
            If binario IsNot Nothing Then
                Dim otro As Byte() = TryCast(destino(campo), Byte())
                If otro Is Nothing OrElse Not binario.SequenceEqual(otro) Then Return False
            ElseIf Not Object.Equals(valor, destino(campo)) Then
                Return False
            End If
        Next
        Return True
    End Function

    Private Shared Function LeerDestinoReplica(ByVal tabla As String, ByVal campoId As String, ByVal id As Object,
                                              ByVal consultar As Func(Of String, Object, DataTable)) As DataTable
        ' La consulta exitosa devuelve una fila incluso cuando falta el destino. Una tabla vacía indica un fallo.
        Dim sql As String = "SELECT destino.* FROM (SELECT 1) AS comprobacion LEFT JOIN `" & tabla &
                            "` AS destino ON destino.`" & campoId & "` = @guid"
        Return consultar(sql, id)
    End Function

    Private Shared Function ValidarRecuperacionReplica(ByVal tabla As String, ByVal fila As DataRow, ByVal identidad As String(),
                                                      ByVal consultar As Func(Of String, Object, DataTable),
                                                      Optional ByRef condicionAlta As String = Nothing,
                                                      Optional ByVal parametrosAlta As Dictionary(Of String, Object) = Nothing) As String
        Dim parametros As New Dictionary(Of String, Object)()
        Dim filtros As New List(Of String)()
        For Each campo As String In identidad
            If Not fila.Table.Columns.Contains(campo) OrElse fila.IsNull(campo) OrElse String.IsNullOrWhiteSpace(fila(campo).ToString()) Then
                Return "identidad local incompleta"
            End If
            Dim nombre As String = "@identidad" & filtros.Count.ToString()
            parametros.Add(nombre, fila(campo))
            filtros.Add("`" & campo & "` <=> " & nombre)
        Next

        Dim dependencias As String
        Select Case tabla
            Case "tb_ticketsec_detalle"
                dependencias = "(SELECT COUNT(*) FROM tb_ticketsec WHERE icveticketec=@identidad0 AND cNumTicketec=@identidad1)=1"
            Case "tb_urg_recepcion"
                If Not fila.Table.Columns.Contains("iNumExpediente") OrElse fila.IsNull("iNumExpediente") OrElse
                   String.IsNullOrWhiteSpace(fila("iNumExpediente").ToString()) Then Return "expediente local incompleto"
                parametros.Add("@expediente", fila("iNumExpediente"))
                dependencias = "(SELECT COUNT(*) FROM tb_paciente WHERE ccvepaciente=@identidad0 AND iNumExpediente=@expediente)=1"
            Case Else
                dependencias = "(SELECT COUNT(*) FROM tb_materiales WHERE ccvematerial=@identidad0)=1 " &
                               "AND (SELECT COUNT(*) FROM cat_almacen WHERE ccvealmacen=@identidad1)=1"
        End Select

        Dim coincidencia As String = "EXISTS (SELECT 1 FROM `" & tabla & "` WHERE " & String.Join(" AND ", filtros) & ")"
        condicionAlta = "NOT " & coincidencia & " AND " & dependencias
        If parametrosAlta IsNot Nothing Then
            For Each parametro As KeyValuePair(Of String, Object) In parametros
                parametrosAlta.Add(parametro.Key, parametro.Value)
            Next
        End If
        Dim sql As String = "SELECT CASE WHEN " & coincidencia & " THEN 1 WHEN " & dependencias & " THEN 0 ELSE 2 END"
        Using verificacion As DataTable = consultar(sql, parametros)
            If verificacion Is Nothing OrElse verificacion.Rows.Count <> 1 Then Return "no se pudo verificar identidad y dependencias en el portal"
            Select Case Convert.ToInt32(verificacion.Rows(0)(0))
                Case 0 : Return Nothing
                Case 1 : Return "existe una fila con la misma identidad en el portal"
                Case Else : Return "falta una dependencia en el portal o hay más de una coincidencia"
            End Select
        End Using
    End Function

    Private Function EncolarAltaFaltante(ByVal tabla As String, ByVal campoId As String, ByVal idLocal As Long, ByVal movimiento As DataRow,
                                       ByVal actualizarLocal As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        Dim parametros As New Dictionary(Of String, Object) From {
            {"@tablaReplica", tabla}, {"@filaReplica", idLocal}, {"@movimiento", movimiento("id")}
        }
        Dim sql As String = "INSERT INTO his_replica (tabla_afectada,tipo_operacion,fecha,id_tabla_afectada,sinc) " &
                            "SELECT @tablaReplica,'INSERT',NOW(),origen.`" & campoId & "`,1 FROM `" & tabla &
                            "` origen WHERE origen.`" & campoId & "`=@filaReplica " &
                            "AND EXISTS(SELECT 1 FROM his_replica u WHERE u.id=@movimiento AND u.tabla_afectada=@tablaReplica " &
                            "AND u.id_tabla_afectada=@filaReplica AND u.tipo_operacion='UPDATE' AND u.sinc=1) " &
                            "AND NOT EXISTS(SELECT 1 FROM his_replica r WHERE r.tabla_afectada=@tablaReplica AND r.id_tabla_afectada=@filaReplica " &
                            "AND ((r.sinc=1 AND r.tipo_operacion IN ('INSERT','DELETE')) OR (r.tipo_operacion='DELETE' AND r.id>@movimiento)))"
        Return actualizarLocal(sql, parametros)
    End Function

    Private ReadOnly motivosReplica As New System.Collections.Concurrent.ConcurrentDictionary(Of Long, Tuple(Of String, Integer, DateTime))()
    Private Shared ReadOnly esperaReplica As Integer() = {5, 15, 30, 60}

    Private Function PuedeVerificarReplica(ByVal movimiento As DataRow) As Boolean
        Dim estado As Tuple(Of String, Integer, DateTime) = Nothing
        Return Not motivosReplica.TryGetValue(Convert.ToInt64(movimiento("id")), estado) OrElse DateTime.UtcNow >= estado.Item3
    End Function

    Private Function InformarVerificacionReplica(ByVal movimiento As DataRow, ByVal referencia As String,
                                                ByVal motivo As String, Optional ByVal confirmado As Boolean = False) As Boolean
        Dim id As Long = Convert.ToInt64(movimiento("id"))
        Dim anterior As Tuple(Of String, Integer, DateTime) = Nothing
        If confirmado Then
            motivosReplica.TryRemove(id, anterior)
        Else
            Dim repetido As Boolean = motivosReplica.TryGetValue(id, anterior) AndAlso anterior.Item1 = motivo
            Dim intento As Integer = If(repetido, Math.Min(anterior.Item2 + 1, esperaReplica.Length - 1), 0)
            If motivosReplica.Count >= 4096 Then motivosReplica.Clear()
            motivosReplica(id) = Tuple.Create(motivo, intento, DateTime.UtcNow.AddSeconds(esperaReplica(intento)))
            If repetido Then Return False
        End If
        Dim texto As String = "Réplica " & id.ToString() & " (" & movimiento("tipo_operacion").ToString() & "): " & referencia & ". " & motivo
        LogEventos.Escribir(texto)
        If Not confirmado Then AgregarLog(100, texto)
        Return confirmado
    End Function

    Private Function CompletarActualizacionReplica(ByVal tabla As String, ByVal campoId As String, ByVal idLocal As Long,
                                                   ByVal datosLocales As DataTable, ByVal movimiento As DataRow,
                                                   ByVal lecturaCompleta As Boolean, ByVal consultar As Func(Of String, Object, DataTable),
                                                   ByVal actualizarLocal As Func(Of String, Dictionary(Of String, Object), Boolean),
                                                   ByVal actualizar As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        Dim identificacion As String = tabla & ", ID local " & idLocal
        Dim referencia As String = identificacion & ". El movimiento sigue pendiente."
        If datosLocales.Rows.Count <> 1 Then
            If Not CerrarReplicaFilaEliminada(tabla, campoId, idLocal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                              datosLocales, movimiento, lecturaCompleta, consultar, actualizarLocal) Then
                AgregarLog(100, "Réplica: no se pudo leer una fila local para el UPDATE de " & referencia)
            End If
            Return False
        End If

        Dim fila As DataRow = datosLocales.Rows(0)
        If String.Equals(tabla, "tb_ts_doctos", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(tabla, "tb_ts_doctos_ftp", StringComparison.OrdinalIgnoreCase) Then
            If Not lecturaCompleta OrElse Not PrepararActualizacionDocumento(tabla, fila) Then
                AgregarLog(100, "Réplica: no se confirmó el documento y su referencia FTP en el portal para " & referencia)
                Return False
            End If
        End If

        Dim campoPortal As String = campoId
        Dim clavePortal As Object = idLocal
        Dim identidad As String() = CamposIdentidadReplica(tabla)
        Dim verificar As Boolean = identidad IsNot Nothing AndAlso Not datosLocales.Columns.Contains("guid_system")
        If verificar AndAlso Not PuedeVerificarReplica(movimiento) Then Return False
        Dim excluidas As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {campoId, "guid_system"}
        Select Case tabla.ToLowerInvariant()
            Case "tb_servicios_sistemas"
                excluidas.UnionWith({"ccveusuario_recibe", "firmado", "fchregistro_recibe", "firma_recibe", "sinc", "foto_servicio", "sinc_system"})
            Case "tb_servicios_sistemas_detalle"
                excluidas.Add("sinc_system")
            Case "tb_ticketsec"
                excluidas.UnionWith({"estatus_control_interno", "control_interno_correcciones"})
            Case "tb_almacen_existencias_series2"
                excluidas.UnionWith({"foto", "sinc"})
            Case "tb_estudiosapoyoresescrito_ftp"
                excluidas.Add("sinc")
        End Select

        If datosLocales.Columns.Contains("guid_system") Then
            Dim guidSistema As Object = fila("guid_system")
            Dim guidBinario As Byte() = TryCast(guidSistema, Byte())
            If IsDBNull(guidSistema) OrElse
                If(guidBinario Is Nothing, String.IsNullOrWhiteSpace(guidSistema.ToString()), guidBinario.Length = 0) Then
                AgregarLog(100, "Réplica: falta el guid_system para el UPDATE de " & referencia)
                Return False
            End If
            campoPortal = "guid_system"
            clavePortal = guidSistema
        ElseIf String.Equals(tabla, "tb_servicios_sistemas", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(tabla, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase) Then
            AgregarLog(100, "Réplica: falta la columna guid_system para el UPDATE de " & referencia)
            Return False
        End If

        ' Los datos y archivos se actualizan en la misma sentencia, incluidos los archivos borrados (NULL).
        Dim parametros As New Dictionary(Of String, Object) From {{"@clave", clavePortal}}
        Dim asignaciones As New List(Of String)()
        For Each columna As DataColumn In datosLocales.Columns
            If excluidas.Contains(columna.ColumnName) Then Continue For
            Dim parametro As String = "@valor" & asignaciones.Count.ToString()
            asignaciones.Add("`" & columna.ColumnName.Replace("`", "``") & "` = " & parametro)
            parametros.Add(parametro, fila(columna))
        Next

        If asignaciones.Count = 0 Then
            AgregarLog(100, "Réplica: no hay columnas para el UPDATE de " & referencia)
            Return False
        End If
        Dim sql As String = "UPDATE `" & tabla.Replace("`", "``") & "` SET " & String.Join(", ", asignaciones) &
                            " WHERE `" & campoPortal.Replace("`", "``") & "` = @clave"
        If verificar Then
            Dim campos = datosLocales.Columns.Cast(Of DataColumn)().Select(Function(columna) columna.ColumnName).
                Where(Function(campo) Not excluidas.Contains(campo)).ToArray()
            Using destino As DataTable = LeerDestinoReplica(tabla, campoId, idLocal, consultar)
                If destino Is Nothing OrElse Not lecturaCompleta OrElse destino.Rows.Count <> 1 OrElse Not destino.Columns.Contains(campoId) Then
                    Return InformarVerificacionReplica(movimiento, identificacion, "No se confirmó la lectura de origen y destino.")
                End If

                If destino.Rows(0).IsNull(campoId) Then
                    Dim motivo As String = ValidarRecuperacionReplica(tabla.ToLowerInvariant(), fila, identidad, consultar)
                    If motivo IsNot Nothing Then Return InformarVerificacionReplica(movimiento, identificacion, motivo)
                    If EncolarAltaFaltante(tabla, campoId, idLocal, movimiento, actualizarLocal) Then
                        Return InformarVerificacionReplica(movimiento, identificacion, "Alta ausente. Se encoló el INSERT de recuperación.")
                    End If
                    Return InformarVerificacionReplica(movimiento, identificacion, "Alta ausente. No se agregó otro INSERT.")
                End If

                If Not CoincidenCamposReplica(fila, destino.Rows(0), identidad) Then
                    Return InformarVerificacionReplica(movimiento, identificacion, "La clave del portal corresponde a otra identidad.")
                End If
                If CoincidenCamposReplica(fila, destino.Rows(0), campos) Then
                    Return InformarVerificacionReplica(movimiento, identificacion, "Confirmado por coincidencia de los campos del UPDATE.", True)
                End If
            End Using

            For indice As Integer = 0 To identidad.Length - 1
                Dim parametro As String = "@control" & indice.ToString()
                Dim valor As Object = fila(identidad(indice))
                Dim binario As String = If(TypeOf valor Is String, "BINARY ", "")
                sql &= " AND " & binario & "`" & identidad(indice) & "` <=> " & binario & parametro
                parametros.Add(parametro, valor)
            Next
            actualizar(sql, parametros)
            Using destino As DataTable = LeerDestinoReplica(tabla, campoId, idLocal, consultar)
                If destino IsNot Nothing AndAlso destino.Rows.Count = 1 AndAlso destino.Columns.Contains(campoId) AndAlso Not destino.Rows(0).IsNull(campoId) AndAlso
                   CoincidenCamposReplica(fila, destino.Rows(0), campos) Then
                    Return InformarVerificacionReplica(movimiento, identificacion, "UPDATE confirmado en el portal.", True)
                End If
            End Using
            Return InformarVerificacionReplica(movimiento, identificacion, "No se confirmó el contenido del UPDATE en el portal.")
        End If
        If String.Equals(tabla, "tb_servicios_sistemas", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(tabla, "tb_servicios_sistemas_detalle", StringComparison.OrdinalIgnoreCase) Then
            ' Un cambio marcado en el portal tiene prioridad hasta completar su descarga.
            sql &= " AND NOT (sinc_system <=> 1)"
        End If
        If Not actualizar(sql, parametros) Then
            AgregarLog(100, "Réplica: no se confirmó el UPDATE de " & referencia)
            Return False
        End If
        Return True
    End Function

    ' Un alta solo se confirma cuando la fila y todos sus archivos están en el portal.
    Private Function CompletarAltaReplica(ByVal tabla As String, ByVal campoId As String, ByVal idLocal As String,
                                        ByVal valores As String, ByVal datosLocales As DataTable,
                                        ByVal archivos As Dictionary(Of String, Byte()), ByVal movimiento As DataRow,
                                        ByVal lecturaCompleta As Boolean,
                                        ByVal actualizarLocal As Func(Of String, Dictionary(Of String, Object), Boolean),
                                        ByVal insertar As Func(Of String, String, Boolean),
                                        ByVal consultar As Func(Of String, Object, DataTable),
                                        ByVal enviarArchivo As Func(Of String, String, String, Object, Byte(), Boolean, Boolean),
                                        ByVal ejecutarPortal As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        Dim identificacion As String = tabla & ", ID local " & idLocal
        Dim referencia As String = identificacion & ". El movimiento sigue pendiente."
        If datosLocales.Rows.Count <> 1 OrElse String.IsNullOrEmpty(campoId) OrElse String.IsNullOrWhiteSpace(valores) Then
            If Not CerrarReplicaFilaEliminada(tabla, campoId, idLocal, datosLocales, movimiento,
                                              lecturaCompleta, consultar, actualizarLocal) Then
                AgregarLog(100, "Réplica: no se pudo leer la fila local para el alta de " & referencia)
            End If
            Return False
        End If

        Dim identidad As String() = CamposIdentidadReplica(tabla)
        If Not datosLocales.Columns.Contains("guid_system") AndAlso
           (identidad IsNot Nothing OrElse String.Equals(tabla, "tb_almacen_bitacora_detalle", StringComparison.OrdinalIgnoreCase) OrElse
            String.Equals(tabla, "tb_movimientos_material", StringComparison.OrdinalIgnoreCase)) Then
            ' El lote se lee por ID. Un UPDATE anterior que sigue pendiente identifica un alta de recuperación.
            ' Un alta ordinaria puede compartir material y fecha con otras partidas válidas.
            Dim idAlta As Long = Convert.ToInt64(movimiento("id"))
            Dim altaDeRecuperacion As Boolean = identidad IsNot Nothing AndAlso movimiento.Table.Rows.Cast(Of DataRow)().Any(
                Function(otra) Convert.ToInt64(otra("id")) < idAlta AndAlso
                    String.Equals(otra("tipo_operacion").ToString(), "UPDATE", StringComparison.OrdinalIgnoreCase) AndAlso
                    String.Equals(otra("tabla_afectada").ToString(), tabla, StringComparison.OrdinalIgnoreCase) AndAlso
                    otra("id_tabla_afectada").ToString() = idLocal)
            If altaDeRecuperacion AndAlso movimiento.Table.Rows.Cast(Of DataRow)().Any(
                Function(otra) String.Equals(otra("tipo_operacion").ToString(), "DELETE", StringComparison.OrdinalIgnoreCase) AndAlso
                    String.Equals(otra("tabla_afectada").ToString(), tabla, StringComparison.OrdinalIgnoreCase) AndAlso
                    otra("id_tabla_afectada").ToString() = idLocal) Then
                Return InformarVerificacionReplica(movimiento, identificacion, "El alta de recuperación espera la resolución del DELETE.")
            End If
            Return CompletarAltaReplicaVerificada(tabla, campoId, idLocal, datosLocales.Rows(0), movimiento,
                                                  lecturaCompleta, If(altaDeRecuperacion, identidad, Nothing),
                                                  identificacion, consultar, ejecutarPortal)
        End If

        Dim guidSistema As Object = Nothing
        If datosLocales.Columns.Contains("guid_system") AndAlso Not datosLocales.Rows(0).IsNull("guid_system") Then
            Dim valorGuid As Object = datosLocales.Rows(0)("guid_system")
            Dim guidBinario As Byte() = TryCast(valorGuid, Byte())
            If If(guidBinario Is Nothing, Not String.IsNullOrWhiteSpace(valorGuid.ToString()), guidBinario.Length > 0) Then
                guidSistema = valorGuid
            End If
        End If

        If Not insertar(tabla, valores) Then
            ' Una coincidencia del ID por sí sola no confirma un INSERT rechazado.
            If guidSistema Is Nothing Then
                AgregarLog(100, "Réplica: no se confirmó el alta y no hay guid_system para verificar " & referencia)
                Return False
            End If
            Using coincidencia As DataTable = consultar("SELECT 1 FROM " & tabla & " WHERE guid_system = @guid", guidSistema)
                If coincidencia Is Nothing OrElse coincidencia.Rows.Count <> 1 Then
                    AgregarLog(100, "Réplica: no se confirmó el alta por guid_system en " & referencia)
                    Return False
                End If
            End Using
        End If

        Dim campoPortal As String = If(guidSistema Is Nothing, campoId, "guid_system")
        Dim valorPortal As Object = If(guidSistema, idLocal)
        For Each archivo As KeyValuePair(Of String, Byte()) In archivos
            If Not enviarArchivo(archivo.Key, tabla, campoPortal, valorPortal, archivo.Value, True) Then
                AgregarLog(100, "Réplica: no se completó el envío de " & archivo.Key & " en " & referencia)
                Return False
            End If
        Next

        Return True
    End Function

    Private Function CompletarAltaReplicaVerificada(ByVal tabla As String, ByVal campoId As String, ByVal idLocal As String,
                                                    ByVal fila As DataRow, ByVal movimiento As DataRow, ByVal lecturaCompleta As Boolean,
                                                    ByVal identidad As String(), ByVal referencia As String,
                                                    ByVal consultar As Func(Of String, Object, DataTable),
                                                    ByVal ejecutarPortal As Func(Of String, Dictionary(Of String, Object), Boolean)) As Boolean
        Dim clave As Long
        If Not PuedeVerificarReplica(movimiento) Then Return False
        If Not lecturaCompleta OrElse Not Long.TryParse(idLocal, clave) Then
            Return InformarVerificacionReplica(movimiento, referencia, "No se confirmó la lectura local del alta.")
        End If
        Dim campos = fila.Table.Columns.Cast(Of DataColumn)().Select(Function(columna) columna.ColumnName).ToArray()
        Using destino As DataTable = LeerDestinoReplica(tabla, campoId, clave, consultar)
            If destino Is Nothing OrElse destino.Rows.Count <> 1 OrElse Not destino.Columns.Contains(campoId) Then
                Return InformarVerificacionReplica(movimiento, referencia, "No se confirmó la lectura del portal para el alta.")
            End If
            If Not destino.Rows(0).IsNull(campoId) Then
                If destino.Columns.Count = campos.Length AndAlso CoincidenCamposReplica(fila, destino.Rows(0), campos) Then
                    Return InformarVerificacionReplica(movimiento, referencia, "INSERT confirmado: la fila del portal coincide campo por campo.", True)
                End If
                Return InformarVerificacionReplica(movimiento, referencia, "El ID ya existe en el portal y su contenido difiere.")
            End If
        End Using

        Dim parametros As New Dictionary(Of String, Object)()
        Dim condicionAlta As String = Nothing
        If identidad IsNot Nothing Then
            Dim motivo As String = ValidarRecuperacionReplica(tabla.ToLowerInvariant(), fila, identidad, consultar, condicionAlta, parametros)
            If motivo IsNot Nothing Then Return InformarVerificacionReplica(movimiento, referencia, motivo)
        End If

        Dim columnas As New List(Of String)()
        For Each campo As String In campos
            parametros.Add("@alta" & columnas.Count.ToString(), fila(campo))
            columnas.Add("`" & campo.Replace("`", "``") & "`")
        Next
        Dim valores = Enumerable.Range(0, columnas.Count).Select(Function(indice) "@alta" & indice.ToString())
        Dim sql As String = "INSERT INTO `" & tabla & "` (" & String.Join(",", columnas) & ") "
        If condicionAlta Is Nothing Then
            sql &= "VALUES (" & String.Join(",", valores) & ")"
        Else
            sql &= "SELECT " & String.Join(",", valores) & " FROM DUAL WHERE " & condicionAlta
        End If
        ejecutarPortal(sql, parametros)
        Using destino As DataTable = LeerDestinoReplica(tabla, campoId, clave, consultar)
            If destino IsNot Nothing AndAlso destino.Rows.Count = 1 AndAlso destino.Columns.Count = campos.Length AndAlso
               Not destino.Rows(0).IsNull(campoId) AndAlso CoincidenCamposReplica(fila, destino.Rows(0), campos) Then
                Return InformarVerificacionReplica(movimiento, referencia, "Alta confirmada campo por campo en el portal.", True)
            End If
        End Using
        Return InformarVerificacionReplica(movimiento, referencia, "No se confirmó el contenido del alta en el portal.")
    End Function

    ''' <summary>
    ''' Envía una columna binaria a la fila indicada del portal.
    ''' </summary>
    Private Function Update_FotoSistema_Central(ByVal Campo As String, ByVal Tabla As String, _
                                        ByVal IdCampo As String, ByVal IdValor As Object, _
                                        ByVal Imagen As Byte(), Optional ByVal confirmarFila As Boolean = False) As Boolean
        Dim cmdtext As String
        cmdtext = "UPDATE " & Tabla & " set " & Campo & "=?File where " & IdCampo & " = @id"
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(cmdtext, cx_MySQL_Central)
                    cmm_Comando.CommandTimeout = 60
                    cmm_Comando.Parameters.AddWithValue("?File", Imagen)
                    cmm_Comando.Parameters.AddWithValue("@id", IdValor)
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                    If confirmarFila AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Update_FotoSistema_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Private Function UsuarioNombre(ByVal CveMedico As String) As String

        Dim tb_medicos As DataTable
        tb_medicos = tb_Recordset_MySQL_local("Select ccvemedico, cnombre, cpriapellido, " & _
                                                   "csegapellido, cdscareaafectada, cgrado, cempleo, " & _
                                                   "cCedulaProf from cat_medico where ccvemedico = '" & CveMedico & "'")

        Dim usuario As String

        With tb_medicos
            Try
                usuario = .Rows(0).Item(1).ToString
                If usuario.Trim = "" Then
                    Return ""
                Else
                    usuario = .Rows(0).Item(6).ToString & " " & _
                                      .Rows(0).Item(1).ToString & " " & _
                                      .Rows(0).Item(2).ToString & " " & _
                                      .Rows(0).Item(3).ToString
                    Return usuario.Trim
                End If
            Catch ex As Exception
                Return ""
            End Try

        End With

        Return ""

    End Function

    Public Async Sub AgregarLog(ByVal tiempo As Integer, ByVal error_s As String)

        If String.IsNullOrWhiteSpace(error_s) Then Return

        Await System.Threading.Tasks.Task.Delay(tiempo)

        Try
            Dim agregarFila As Action =
                Sub()
                    Dim fila As New System.Windows.Forms.ListViewItem(Calcula_FechaActual().ToString())
                    fila.SubItems.Add(error_s)
                    lstLog.Items.Add(fila)
                End Sub

            If lstLog.InvokeRequired Then
                lstLog.Invoke(agregarFila)
            Else
                agregarFila()
            End If
        Catch ex2 As Exception
            LogEventos.Escribir("AgregarLog. " & ex2.Message)
        End Try

    End Sub

    'DETENER proceso

    Private Sub DetenerProcesoSP()

        SyncLock bloqueoProcesoSP
            If cts IsNot Nothing Then cts.Cancel()
        End SyncLock

    End Sub

    Private Sub IniciarProcesosSP()

        SyncLock bloqueoProcesoSP
            If Not CentralDisponible OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 Then Return
            If (cargaEstudiosTarea Is Nothing OrElse cargaEstudiosTarea.IsCompleted) AndAlso Not String.IsNullOrWhiteSpace(cadenaLocalEstudios) Then
                Dim conexionEstudios As String = cadenaLocalEstudios
                Dim tokenEstudios As CancellationToken = cancelarCargaEstudios.Token
                cargaEstudiosTarea = Task.Run(Sub() EjecutarCargaEstudios(conexionEstudios, tokenEstudios), tokenEstudios)
            End If
            If export_hosting_tarea IsNot Nothing AndAlso Not export_hosting_tarea.IsCompleted Then Return
            If cts IsNot Nothing Then cts.Dispose()
            Dim solicitud As New CancellationTokenSource()
            cts = solicitud
            ' Mantener una sola barrera de cancelación y cierre para ambas tareas.
            Dim token = solicitud.Token
            export_hosting_tarea = Task.WhenAll(
                Task.Run(Sub() ExportarDataToHostingSP_Load(token, AddressOf ExportarDataToHostingSP), token),
                Task.Run(Sub() ExportarDataToHostingSP_Load(token, AddressOf ExportarDataToHostingSP_Almacen), token))
        End SyncLock

    End Sub

    Private Sub ReiniciarProcesoSP()

        IniciarProcesosSP()

    End Sub

    Dim load_init As Boolean = True

#End Region

#Region "Portal Cliente"

    ''' <summary>
    ''' Configuarciones Varioas de Operación. Devielve el valor configurado en Datos de Unidad
    ''' </summary>
    ''' <param name="concepto"></param>
    ''' <returns></returns>
    ''' <remarks></remarks>
    Private Function getValorConfiguracion(ByVal concepto As String) As String

        Try
            Dim tb_valor As DataTable
            tb_valor = tb_Recordset_MySQL_local("SELECT ccvematerial as valor from cat_materiales_configuracion where cConcepto = '" & concepto & "'")

            Return tb_valor.Rows(0).Item("valor").ToString
        Catch ex As Exception
            Return "0"
        End Try

        Return "0"

    End Function

    'Shared Function getClienteData(clues As String) As DataTable

    '    Dim dt As New System.Data.DataTable

    '    Try

    '        Dim version As Integer = 0
    '        Dim json As String = ""
    '        Dim url As String = ""

    '        ' ======= CONFIGURACIÓN DE PROTOCOLOS DE SEGURIDAD ========
    '        ' Forzar el uso de TLS 1.2, TLS 1.1 y TLS 1.0
    '        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12

    '        '=========================================

    '        ' URL de hsitomedic
    '        url = String.Format("https://admin.histomedic.mx/Enlace/getDataClues")

    '        Dim request As WebRequest
    '        request = WebRequest.Create(url)
    '        Dim response As WebResponse
    '        Dim postData As String = "clues=" & clues
    '        Dim data As Byte() = Encoding.UTF8.GetBytes(postData)

    '        request.Method = "POST"
    '        request.ContentType = "application/x-www-form-urlencoded"
    '        request.ContentLength = data.Length

    '        Dim stream As Stream = request.GetRequestStream()
    '        stream.Write(data, 0, data.Length)
    '        stream.Close()

    '        response = request.GetResponse()
    '        Dim sr As New StreamReader(response.GetResponseStream())

    '        json = sr.ReadToEnd

    '        'Dim cliente_data = Newtonsoft.Json.JsonConvert.DeserializeObject(json)
    '        dt = Newtonsoft.Json.JsonConvert.DeserializeObject(Of DataTable)(json)
    '        Return dt

    '    Catch ex As Exception
    '        Return dt
    '    End Try

    '    Return dt

    'End Function

    '=== Cirugias === === === === === === === === === === === === ===

    Private Sub EnviarWhatsApp(ByVal IdCirugia As Integer)

        Try

            If IdCirugia = 0 Then
                Exit Sub
            End If

            Dim tb_cirugiascontrol As DataTable
            tb_cirugiascontrol = tb_Recordset_MySQL_local("SELECT " & _
                                                     "tb_cirugiascontrol.fchCirugia, tb_cirugiascontrol.ccvemedicoInterviene, " & _
                                                     "tb_cirugiascontrol.clasificacion, tb_cirugiascontrol.cIndicacionesPaciente, tb_cirugiascontrol.cTipoIntervencion, tb_cirugiascontrol.ccvepaciente " & _
                                                     "FROM tb_cirugiascontrol " & _
                                                     "where " & _
                                                     "tb_cirugiascontrol.id = '" & IdCirugia & "'")
            Dim OI_FechaCirugia As String = ""
            Try
                OI_FechaCirugia = Format(CDate(tb_cirugiascontrol.Rows(0).Item("fchCirugia").ToString), "dd/MM/yyyy HH:mm")
            Catch ex As Exception
                OI_FechaCirugia = "Pendiente Programar"
                Exit Sub
            End Try

            Dim tb_paciente As DataTable
            tb_paciente = tb_Recordset_MySQL_local("Select nombre_completo " & _
                                                   "from tb_paciente " & _
                                                   "where ccvepaciente = '" & tb_cirugiascontrol.Rows(0).Item("ccvepaciente").ToString & "'")

            Dim tb_paciente2 As DataTable
            tb_paciente2 = tb_Recordset_MySQL_local("Select cTelFax " & _
                                                   "from tb_paciente2 " & _
                                                   "where ccvepaciente = '" & tb_cirugiascontrol.Rows(0).Item("ccvepaciente").ToString & "'")


            Dim cat_consultorio As DataTable
            cat_consultorio = tb_Recordset_MySQL_local("Select MensajeCemaCorreoOI, cNombreAbreviado, cDomicilio, cTelefono from cat_consultorio where cCLUES = '" & Me.CLUES & "'")


            ' == WhatsApp == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == ==

            Dim cIndicacionesPaciente As String = tb_cirugiascontrol.Rows(0).Item("cIndicacionesPaciente").ToString
            If Len(cIndicacionesPaciente.Trim) = 0 Then
                cIndicacionesPaciente = "NR"
            End If

            Dim tb_cliente As New DataTable
            tb_cliente = tb_ClienteData

            If Len(tb_paciente2.Rows(0).Item("cTelFax").ToString) = 10 Then
                If Funciones.WA_OrdenInternamientoCirugia(
                     tb_cliente,
                     tb_paciente2.Rows(0).Item("cTelFax").ToString, _
                     tb_paciente.Rows(0).Item("nombre_completo").ToString, _
                     cat_consultorio.Rows(0).Item("cNombreAbreviado").ToString, _
                     Format(CDate(tb_cirugiascontrol.Rows(0).Item("fchCirugia").ToString), "dd/MM/yyyy"), _
                     Format(CDate(tb_cirugiascontrol.Rows(0).Item("fchCirugia").ToString), "HH:mm"), _
                     Me.UsuarioNombre(tb_cirugiascontrol.Rows(0).Item("ccvemedicoInterviene").ToString), _
                     "", "", "", _
                     "CIRUGÍA", _
                     Me.getValorConfiguracion("TIEMPO_INGRESO_CIRUGIAS"), _
                     cIndicacionesPaciente, _
                     cat_consultorio.Rows(0).Item("cDomicilio").ToString, _
                     cat_consultorio.Rows(0).Item("cTelefono").ToString,
                     tb_cirugiascontrol.Rows(0).Item("cTipoIntervencion").ToString, Format(IdCirugia, "000000")
                    ) Then

                End If
            End If

            ' == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == == ==

        Catch ex As Exception

            AgregarLog(500, ex.Message & ". Error al enviar WA Folio: " & IdCirugia)

            'Me.lstLog.Items.Add(Calcula_FechaActual.ToString)
            'Me.lstLog.Items(lstLog.Items.Count - 1).SubItems.Add(ex.Message & ". Error al enviar WA Folio: " & IdCirugia)
        End Try

    End Sub

    ''' <summary>
    ''' Importar Cirugias Temporal OK
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub ImportarCirugiaTemporal()


        Dim ssf_cirugiascontrol_central As DataTable
        ssf_cirugiascontrol_central = tb_Recordset_MySQL_Central("SELECT " & _
                                                                 "ssf_cirugiascontrol.* " & _
                                                                 "FROM ssf_cirugiascontrol " & _
                                                                 "where ssf_cirugiascontrol.sinc = 0")

        If ssf_cirugiascontrol_central Is Nothing OrElse ssf_cirugiascontrol_central.Rows.Count = 0 Then
            Exit Sub
        End If

        Me.ProgressBarX1.Minimum = 0
        Me.ProgressBarX1.Maximum = ssf_cirugiascontrol_central.Rows.Count
        For i As Integer = 0 To ssf_cirugiascontrol_central.Rows.Count - 1
            If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Exit For
            If Not GuardarCx(ssf_cirugiascontrol_central, i) Then
                AgregarLog(100, "Cirugía pendiente de confirmar, solicitud " & ssf_cirugiascontrol_central.Rows(i)("Id").ToString())
            End If

            Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1

        Next

        Me.ProgressBarX1.Value = 0

    End Sub

    Private Function getPacienteNombreCompleto(ByVal paciente_id As Integer) As String

        Dim tb_paciente As DataTable
        tb_paciente = tb_Recordset_MySQL_local("Select CONCAT_WS(' ', cNombre, cPriApellido, cSegApellido) AS nombre_completo from tb_paciente where icvepaciente = " & paciente_id & "")
        If tb_paciente.Rows.Count = 0 Then
            Return ""
        Else
            Return tb_paciente.Rows(0).Item("nombre_completo").ToString
        End If

    End Function

    Private Function getPacienteNombreCompletoFromClave(ByVal ccvepaciente As String) As String

        Dim tb_paciente As DataTable
        tb_paciente = tb_Recordset_MySQL_local("Select CONCAT_WS(' ', cNombre, cPriApellido, cSegApellido) AS nombre_completo from tb_paciente where ccvepaciente = '" & ccvepaciente & "'")
        If tb_paciente.Rows.Count = 0 Then
            Return ""
        Else
            Return tb_paciente.Rows(0).Item("nombre_completo").ToString
        End If

    End Function

    Private Function getPacienteNumExpediente(ByVal ccvepaciente As String) As String

        Dim tb_paciente As DataTable
        tb_paciente = tb_Recordset_MySQL_local("Select iNumExpediente from tb_paciente where ccvepaciente = '" & ccvepaciente & "'")
        If tb_paciente.Rows.Count = 0 Then
            Return ""
        Else
            Return tb_paciente.Rows(0).Item("iNumExpediente").ToString
        End If

    End Function

    Private Function getCvePaciente(ByVal paciente_id As Integer) As String

        Dim tb_paciente As DataTable
        tb_paciente = tb_Recordset_MySQL_local("Select ccvepaciente from tb_paciente where icvepaciente = " & paciente_id & "")
        If tb_paciente.Rows.Count = 0 Then
            Return ""
        Else
            Return tb_paciente.Rows(0).Item("ccvepaciente").ToString
        End If

    End Function

    Private Function getPacienteEmail(ByVal paciente_id As Integer) As String

        Dim tb_paciente As DataTable
        tb_paciente = tb_Recordset_MySQL_local("Select tb_paciente2.email from " & _
                                               "tb_paciente " & _
                                               "INNER JOIN tb_paciente2 ON (tb_paciente2.ccvepaciente = tb_paciente.ccvepaciente) " & _
                                               "where tb_paciente.icvepaciente = " & paciente_id & "")
        If tb_paciente.Rows.Count = 0 Then
            Return ""
        Else
            Return tb_paciente.Rows(0).Item("email").ToString
        End If

    End Function

    Private Function getEspecialidadMedico(ByVal ccvemedico As String) As String

        Dim temp As DataTable
        temp = tb_Recordset_MySQL_local("SELECT cEspecialidad FROM cat_medico where ccvemedico = '" & ccvemedico & "'")

        Dim cat_servicios As DataTable
        cat_servicios = tb_Recordset_MySQL_local("Select * from cat_servicios where cdscservicio = '" & Trim(temp.Rows(0).Item("cEspecialidad").ToString) & "'")

        If cat_servicios.Rows.Count > 0 Then
            Return Trim(temp.Rows(0).Item("cEspecialidad").ToString)
        Else

            If Insert_local("cat_servicios", _
                              "cdscareaafectada = 'CONSULTA EXTERNA', " & _
                              "cdscservicio = '" & Trim(temp.Rows(0).Item("cEspecialidad").ToString) & "', " & _
                              "ccvematerial = '', " & _
                              "cCluesDivision = '" & Me.CLUES & "', " & _
                              "iConsultaGeneral = '0', " & _
                              "iRecepcionUrgencias = '0', " & _
                              "iEgresoGrupal = '0', " & _
                              "iCert_PreservConsejeria = '0', " & _
                              "iOrdenInternamiento = '0', " & _
                              "iValidacionCE = '0', " & _
                              "iPermiteConcpetosRepetidos = '0', " & _
                              "iRequiereHC = '0', " & _
                              "iObligatorio_EqUtilizado_NE = '0', " & _
                              "iObligatorio_CIEMorfo = '0', " & _
                              "iPermiteMultipleCita = '0', " & _
                              "iAgendaSubsecuentes = '0', " & _
                              "iAgendaLab = '0', " & _
                              "icveclave = '0', " & _
                              "fchregistro = current_timestamp, " & _
                              "ccveusuario = 'histomedic_portal', " & _
                              "iActivo = '1'") Then

                Return Trim(temp.Rows(0).Item("cEspecialidad").ToString)

            End If

        End If

    End Function

    Public Function GuardarCx(tbcx_central As DataTable, row_i As Integer) As Boolean
        Dim id As Integer, paciente As Integer
        If Not ConfirmarCirugia(tbcx_central, row_i, id, paciente) Then Return False
        Dim medico = tbcx_central.Rows(row_i)("doctor_id").ToString()
        Try
            EnviarWhatsApp(id)
        Catch ex As Exception
            LogEventos.Escribir("Aviso de cirugía: " & ex.GetType().Name)
        End Try
        Try
            Me.EnviarMail(id, getPacienteEmail(paciente), getPacienteNombreCompleto(paciente), medico)
        Catch ex As Exception
            LogEventos.Escribir("Correo de cirugía: " & ex.GetType().Name)
        End Try
        Return True
    End Function

    Private Function ConfirmarCirugia(tbcx_central As DataTable, row_i As Integer, ByRef id As Integer, ByRef paciente As Integer) As Boolean
        SyncLock bloqueoCirugias
            Try
                Dim fila = tbcx_central.Rows(row_i)
                Dim solicitud As Integer = Convert.ToInt32(fila("Id"))
                If solicitud <= 0 OrElse Not String.Equals(Me.CLUES, fila("clues").ToString(), StringComparison.OrdinalIgnoreCase) Then Return False
                If Not CentralDisponible OrElse pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
                If Not fila.IsNull("paciente_id") AndAlso Not String.IsNullOrWhiteSpace(fila("paciente_id").ToString()) AndAlso
                   Not Integer.TryParse(fila("paciente_id").ToString(), paciente) Then Return False
                If paciente <= 0 Then
                    If Not setPaciente(tbcx_central, row_i, paciente) OrElse paciente <= 0 Then Return False
                End If
                Dim clavePaciente = getCvePaciente(paciente)
                Dim medico = fila("doctor_id").ToString()
                Dim usuario = fila("ccveusuario").ToString()
                Dim intervencion = fila("cirugia").ToString()
                If String.IsNullOrWhiteSpace(clavePaciente) OrElse String.IsNullOrWhiteSpace(medico) OrElse
                   String.IsNullOrWhiteSpace(intervencion) OrElse fila.IsNull("fecha_cirugia") OrElse fila.IsNull("fecha_cirugia_hora_ini") Then Return False
                Dim fecha = CDate(fila("fecha_cirugia")).Date.Add(TimeSpan.Parse(fila("fecha_cirugia_hora_ini").ToString()))
                Dim especialidad = getEspecialidadMedico(medico)
                Dim idLocal As Integer = If(fila.IsNull("id_cirugia_local"), 0, Convert.ToInt32(fila("id_cirugia_local")))
                Dim datos As New Dictionary(Of String, Object) From {
                    {"@unidad", Me.CLUES}, {"@paciente", clavePaciente}, {"@fecha", fecha},
                    {"@medico", medico}, {"@usuario", usuario}, {"@cirugia", intervencion}, {"@area", especialidad}}
                id = BuscarCirugiaLocal(datos, idLocal)
                If id < 0 Then Return False
                If id = 0 Then
                    ' La lectura fue correcta y no hay otra cirugía del paciente en ese horario.
                    datos.Add("@sala", fila("quirofano_id"))
                    datos.Add("@duracion", fila("duracion_cirugia"))
                    datos.Add("@requisitos", fila("requerimientos_especiales").ToString())
                    datos.Add("@email", getPacienteEmail(paciente))
                    datos.Add("@indicaciones", fila("indicaciones_paciente").ToString())
                    datos.Add("@enfermeria", fila("indicaciones_enfermeria").ToString())
                    Dim alta As String = "INSERT INTO tb_cirugiascontrol (clues,fchregistro,ccvepaciente,clasificacion,icvequirofano,duracion," &
                        "ccvemedico,cdscareaafectada,Id_Recepcion,IdDestino,destino_especifique,IdProcedencia,cEstatus,iOrdenInternProgCx," &
                        "cClasificacionIngreso,fchCirugia,ccvemedicoInterviene,icvediagnostico,cDxAmpliado,boolTipoD,cTipoIntervencion," &
                        "ccvematerial,iOI_Costo,ccveanterior,icveprocedimiento,boolProgramado,cClasificacion,cOI_ReqHosp,iDiasEstancia," &
                        "cdscservicioIngresa,cRequerimientos,cRequerimientosAdicionales,cOI_PresnetarseEn,email_confirma,cIndicacionesPaciente," &
                        "cIndicacionesEnfermeria,cOI_DonacionSangre,iOI_NumDonadores,iNueva) " &
                        "SELECT @unidad,CURRENT_TIMESTAMP,@paciente,'CIRUGÍA',@sala,@duracion,@usuario,@area,0,1,'HOSPITALIZACION',2," &
                        "'PROGRAMADA',0,'CIRUGÍA',@fecha,@medico,'','','',@cirugia,'',0,'','','SI','CIRUGIA ELECTIVA','SI',1," &
                        "'HOSPITALIZACION',@requisitos,@requisitos,'ADMISION HOSPITALARIA',@email,@indicaciones,@enfermeria,'',0,1 " &
                        "FROM (SELECT 1) origen LEFT JOIN tb_cirugiascontrol c ON c.clues=@unidad AND c.ccvepaciente=@paciente " &
                        "AND c.fchCirugia=@fecha WHERE c.Id IS NULL"
                    If Not Update_local(alta, datos) Then Return False
                    id = BuscarCirugiaLocal(datos, 0)
                    If id <= 0 Then Return False
                End If

                ' No atribuir a otra solicitud una cirugía ya enlazada. Verificar el vínculo antes de crear la cita.
                Dim enlace As New Dictionary(Of String, Object) From {{"@id", id}, {"@solicitud", solicitud}, {"@unidad", Me.CLUES}}
                If idLocal = 0 Then
                    If Not Update_Central("UPDATE ssf_cirugiascontrol s LEFT JOIN ssf_cirugiascontrol otra ON otra.id_cirugia_local=@id " &
                        "AND otra.Id<>s.Id AND otra.clues=s.clues SET s.id_cirugia_local=@id WHERE s.Id=@solicitud AND s.clues=@unidad " &
                        "AND s.sinc=0 AND COALESCE(s.id_cirugia_local,0)=0 AND otra.Id IS NULL", enlace) Then Return False
                End If
                Using vinculo = tb_Recordset_MySQL_Central("SELECT Id FROM ssf_cirugiascontrol WHERE clues=@unidad AND id_cirugia_local=@id LIMIT 2", enlace)
                    If vinculo Is Nothing OrElse vinculo.Rows.Count <> 1 OrElse Convert.ToInt32(vinculo.Rows(0)(0)) <> solicitud Then Return False
                End Using

                datos.Add("@id", id)
                Dim completa As Boolean
                Using cita = tb_Recordset_MySQL_local("SELECT ccvepaciente FROM tb_citasingresos WHERE Id_tb_cirugiascontrol=@clave LIMIT 2", id, completa)
                    If Not completa OrElse cita.Rows.Count > 1 Then Return False
                    If cita.Rows.Count = 0 Then
                        If Not Update_local("INSERT INTO tb_citasingresos (clues,Id_tb_cirugiascontrol,ccvepaciente,ccvemedico,cdscareaafectada," &
                            "fchCita,cEstatus,iEstatus,cMotivo,cdscServicioSolicita,clasificacion,fchregistro,ccvemedicoreg) " &
                            "SELECT @unidad,@id,@paciente,@medico,'HOSPITALIZACION',@fecha,'PROGRAMADA',0,@cirugia,@area,'CIRUGÍA',CURRENT_TIMESTAMP,@medico " &
                            "FROM (SELECT 1) origen LEFT JOIN tb_citasingresos c ON c.Id_tb_cirugiascontrol=@id WHERE c.id IS NULL", datos) Then Return False
                    ElseIf cita.Rows(0)(0).ToString() <> clavePaciente Then
                        Return False
                    End If
                End Using
                enlace.Add("@fecha", fecha)
                enlace.Add("@medico", medico)
                enlace.Add("@cirugia", intervencion)
                If Not Update_Central("UPDATE ssf_cirugiascontrol SET sinc=1 WHERE Id=@solicitud AND clues=@unidad AND id_cirugia_local=@id " &
                    "AND sinc=0 AND TIMESTAMP(fecha_cirugia,fecha_cirugia_hora_ini)=@fecha AND doctor_id=@medico AND cirugia=@cirugia", enlace) Then Return False
                Return True
            Catch ex As Exception
                AgregarLog(100, "Cirugía pendiente: " & ex.GetType().Name)
                Return False
            End Try
        End SyncLock
    End Function

    ' -1 indica error o ambigüedad. Solo un cero autoriza un alta.
    Private Function BuscarCirugiaLocal(datos As Dictionary(Of String, Object), idLocal As Integer) As Integer
        Dim completa As Boolean
        Dim filtro As String = "ccvepaciente=@paciente AND fchCirugia=@fecha"
        If idLocal > 0 Then
            datos("@vinculo") = idLocal
            filtro = "Id=@vinculo AND ccvepaciente=@paciente"
        End If
        Using filas = tb_Recordset_MySQL_local("SELECT Id,ccvemedico,ccvemedicoInterviene,cTipoIntervencion FROM tb_cirugiascontrol " &
                                              "WHERE clues=@unidad AND " & filtro & " LIMIT 2", datos, completa)
            If Not completa Then Return -1
            If filas.Rows.Count = 0 AndAlso idLocal = 0 Then Return 0
            If filas.Rows.Count <> 1 Then Return -1
            Dim fila = filas.Rows(0)
            If idLocal = 0 AndAlso (fila("ccvemedico").ToString() <> datos("@usuario").ToString() OrElse
                fila("ccvemedicoInterviene").ToString() <> datos("@medico").ToString() OrElse
                fila("cTipoIntervencion").ToString() <> datos("@cirugia").ToString()) Then Return -1
            Return Convert.ToInt32(fila("Id"))
        End Using
    End Function

    '=== === === === === === === === === === === === === === === === 

    Public Function EnviarMail(ByVal IdCirugia As Integer, ByVal email As String, ByVal nombre_completo As String, ByVal CveMedicoAdscrito As String) As Boolean

        Try

            If IdCirugia = 0 Then
                Return False
            End If

            Dim temp As DataTable
            temp = tb_Recordset_MySQL_local("SELECT " & _
                                                     "tb_cirugiascontrol.fchCirugia, tb_cirugiascontrol.ccvepaciente, tb_cirugiascontrol.cTipoIntervencion, tb_cirugiascontrol.cIndicacionesPaciente " & _
                                                     "FROM tb_cirugiascontrol " & _
                                                     "where " & _
                                                     "tb_cirugiascontrol.id = '" & IdCirugia & "'")
            Dim OI_FechaCirugia As String = ""
            Try
                OI_FechaCirugia = Format(CDate(temp.Rows(0).Item("fchCirugia").ToString), "dd/MM/yyyy HH:mm")
            Catch ex As Exception
                OI_FechaCirugia = "Pendiente Programar"
            End Try


            Dim cat_consultorio As DataTable
            cat_consultorio = tb_Recordset_MySQL_local("Select MensajeCemaCorreoOI, cNombreAbreviado, cEncabezadoSria from cat_consultorio where cCLUES = '" & Me.CLUES & "'")

            Dim Mensaje As String = cat_consultorio.Rows(0).Item("MensajeCemaCorreoOI").ToString
            Mensaje = Mensaje.Replace("Encabezado_1", cat_consultorio.Rows(0).Item("cNombreAbreviado").ToString)
            Mensaje = Mensaje.Replace("Encabezado_2", cat_consultorio.Rows(0).Item("cEncabezadoSria").ToString)
            Mensaje = Mensaje.Replace("OI_NumExpediente", getPacienteNumExpediente(temp.Rows(0).Item("ccvepaciente").ToString))
            Mensaje = Mensaje.Replace("OI_Folio", Format(IdCirugia, "000000"))
            Mensaje = Mensaje.Replace("OI_FechaCirugia", OI_FechaCirugia)
            Mensaje = Mensaje.Replace("OI_Cirugia", temp.Rows(0).Item("cTipoIntervencion").ToString)
            Mensaje = Mensaje.Replace("OI_IndicacionesPaciente", temp.Rows(0).Item("cIndicacionesPaciente").ToString)

            '********************************************************************************
            If email <> "" Then
                If FacturacionEnviarOrdenInternamiento.EnviarOrdenInternamiento(nombre_completo, _
                                                                       email, _
                                                                       "CONFIRMACIÓN DE ORDEN DE INTERNAMIENTO", _
                                                                        Mensaje, IdCirugia, False) Then
                End If
            End If

            '********************************************************************************

            '********************************************************************************
            Dim tb_mail As DataTable
            tb_mail = tb_Recordset_MySQL_local("Select email from cat_medico where ccvemedico = '" & CveMedicoAdscrito & "'")

            If tb_mail.Rows(0).Item("email").ToString <> "" Then
                'Funciones.Msj_AdvOnly("El medico seleccionado no tiene correo electrónico registrado, deberá notificar vía telefónica")
                FacturacionEnviarOrdenInternamiento.EnviarOrdenInternamiento(nombre_completo, _
                                                                             tb_mail.Rows(0).Item("email").ToString, _
                                                                             "CONFIRMACIÓN DE ORDEN DE INTERNAMIENTO", _
                                                                              Mensaje, IdCirugia, True)
            End If
            '********************************************************************************

        Catch ex As Exception
        End Try

    End Function


#End Region

#Region "MySQL"

    Public Function Insert_Admin(ByVal query As String) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If cx_MySQL_Admin.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(query, cx_MySQL_Admin)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Admin)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "Insert_Admin", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Insert_Admin(ByVal NomTabla As String, ByVal ValorSET As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Insert into " & NomTabla & _
                 " SET " & ValorSET


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If cx_MySQL_Admin.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Admin)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Admin)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "Insert_Admin", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Property cx_MySQL_Admin() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_Admin
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_Admin = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_Admin(ByVal Comando As String) As Data.DataTable
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (Not CentralDisponible AndAlso Interlocked.CompareExchange(comprobacionCentralActiva, 0, 0) = 0) Then Return Nothing
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse (Not CentralDisponible AndAlso Interlocked.CompareExchange(comprobacionCentralActiva, 0, 0) = 0) Then Return Nothing
            If cx_MySQL_Admin.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return Nothing
            End If
            Dim tabla As New DataTable()
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using comandoCentral As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_Admin)
                    Using adaptador As New MySqlConnector.MySqlDataAdapter(comandoCentral)
                        adaptador.Fill(tabla)
                        RegistrarActividadCentral(cx_MySQL_Admin)
                    End Using
                End Using
                Return tabla
            Catch ex As Exception
                tabla.Dispose()
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "tb_Recordset_MySQL_Admin", reloj)
                Return Nothing
            End Try
        End SyncLock
    End Function

    Public Function Update_Admin(ByVal Cadena As String) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If cx_MySQL_Admin.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Admin)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Admin)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "Update_Admin", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Update_Admin(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If cx_MySQL_Admin.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Admin)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Admin)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "Update_Admin", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Test_MySQL_Admin(ByVal str_ConStr As String) As Boolean
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Admin)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                If cx_MySQL_Admin.State = ConnectionState.Open Then Return True
                If cx_MySQL_Admin.State <> ConnectionState.Closed Then cx_MySQL_Admin.Close()
                Dim opciones As New MySqlConnector.MySqlConnectionStringBuilder(str_ConStr)
                opciones.ConnectionTimeout = 10
                opciones.DefaultCommandTimeout = 30
                opciones.Keepalive = 60
                cx_MySQL_Admin.ConnectionString = opciones.ConnectionString
                cx_MySQL_Admin.Open()
                Using comando As New MySqlConnector.MySqlCommand("SET time_zone = 'America/Mexico_City';", cx_MySQL_Admin)
                    comando.CommandTimeout = 10
                    comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Admin)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Admin, "Test_MySQL_Admin", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    '****** Central Async ***********************************************

    Public Function Insert_CentralAsync(ByVal query As String) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(query, cx_MySQL_CentralAsync)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Insert_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Insert_CentralAsync(ByVal NomTabla As String, ByVal ValorSET As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Insert into " & NomTabla & _
                 " SET " & ValorSET


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsync)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Insert_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Property cx_MySQL_CentralAsync() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_CentralAsync
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_CentralAsync = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_CentralAsync(ByVal Comando As String, Optional ByVal guidSistema As Object = Nothing) As Data.DataTable
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return Nothing
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return Nothing
            End If
            Dim tabla As New DataTable()
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using comandoCentral As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_CentralAsync)
                    AgregarParametrosConsultaCentral(comandoCentral, guidSistema, "@guid")
                    Using adaptador As New MySqlConnector.MySqlDataAdapter(comandoCentral)
                        adaptador.Fill(tabla)
                        RegistrarActividadCentral(cx_MySQL_CentralAsync)
                    End Using
                End Using
                Return tabla
            Catch ex As Exception
                tabla.Dispose()
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "tb_Recordset_MySQL_CentralAsync", reloj)
                Return Nothing
            End Try
        End SyncLock
    End Function

    Public Function Update_CentralAsync(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsync)
                    If parametros IsNot Nothing Then
                        For Each parametro As KeyValuePair(Of String, Object) In parametros
                            cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
                            If TypeOf parametro.Value Is Byte() Then cmm_Comando.CommandTimeout = 60
                        Next
                    End If
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                    If parametros IsNot Nothing AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Update_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Update_CentralAsync(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsync)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Update_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Test_MySQL_CentralAsync(ByVal str_ConStr As String) As Boolean
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                If cx_MySQL_CentralAsync.State = ConnectionState.Open Then Return True
                If cx_MySQL_CentralAsync.State <> ConnectionState.Closed Then cx_MySQL_CentralAsync.Close()
                Dim opciones As New MySqlConnector.MySqlConnectionStringBuilder(str_ConStr)
                opciones.ConnectionTimeout = 10
                opciones.DefaultCommandTimeout = 30
                opciones.Keepalive = 60
                cx_MySQL_CentralAsync.ConnectionString = opciones.ConnectionString
                cx_MySQL_CentralAsync.Open()
                Using comando As New MySqlConnector.MySqlCommand("SET time_zone = 'America/Mexico_City';", cx_MySQL_CentralAsync)
                    comando.CommandTimeout = 10
                    comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Test_MySQL_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Private Function Update_FotoSistema_CentralAsync(ByVal Campo As String, ByVal Tabla As String, _
                                       ByVal IdCampo As String, ByVal IdValor As Object, _
                                       ByVal Imagen As Byte(), Optional ByVal confirmarFila As Boolean = False) As Boolean
        Dim cmdtext As String
        cmdtext = "UPDATE " & Tabla & " set " & Campo & "=?File where " & IdCampo & " = @id"
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(cmdtext, cx_MySQL_CentralAsync)
                    cmm_Comando.CommandTimeout = 60
                    cmm_Comando.Parameters.AddWithValue("?File", Imagen)
                    cmm_Comando.Parameters.AddWithValue("@id", IdValor)
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                    If confirmarFila AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Update_FotoSistema_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Delete_CentralAsync(ByVal Cadena As String, Optional ByVal claveReplica As Object = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsync)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsync) Then Return False
            If cx_MySQL_CentralAsync.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsync)
                    If claveReplica IsNot Nothing Then cmm_Comando.Parameters.AddWithValue("@clave", claveReplica)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsync)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsync, "Delete_CentralAsync", reloj)
                Return False
            End Try
        End SyncLock
    End Function


    '****** Central Async ALM ***********************************************

    Public Function Insert_CentralAsyncALM(ByVal query As String) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(query, cx_MySQL_CentralAsyncALM)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Insert_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Insert_CentralAsyncALM(ByVal NomTabla As String, ByVal ValorSET As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Insert into " & NomTabla & _
                 " SET " & ValorSET


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsyncALM)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Insert_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Property cx_MySQL_CentralAsyncALM() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_CentralAsyncALM
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_CentralAsyncALM = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_CentralAsyncALM(ByVal Comando As String, Optional ByVal guidSistema As Object = Nothing) As Data.DataTable
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return Nothing
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return Nothing
            End If
            Dim tabla As New DataTable()
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using comandoCentral As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_CentralAsyncALM)
                    AgregarParametrosConsultaCentral(comandoCentral, guidSistema, "@guid")
                    Using adaptador As New MySqlConnector.MySqlDataAdapter(comandoCentral)
                        adaptador.Fill(tabla)
                        RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                    End Using
                End Using
                Return tabla
            Catch ex As Exception
                tabla.Dispose()
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "tb_Recordset_MySQL_CentralAsyncALM", reloj)
                Return Nothing
            End Try
        End SyncLock
    End Function

    Public Function Update_CentralAsyncALM(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsyncALM)
                    If parametros IsNot Nothing Then
                        For Each parametro As KeyValuePair(Of String, Object) In parametros
                            cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
                            If TypeOf parametro.Value Is Byte() Then cmm_Comando.CommandTimeout = 60
                        Next
                    End If
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                    If parametros IsNot Nothing AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Update_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Update_CentralAsyncALM(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsyncALM)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Update_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Test_MySQL_CentralAsyncALM(ByVal str_ConStr As String) As Boolean
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                If cx_MySQL_CentralAsyncALM.State = ConnectionState.Open Then Return True
                If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Closed Then cx_MySQL_CentralAsyncALM.Close()
                Dim opciones As New MySqlConnector.MySqlConnectionStringBuilder(str_ConStr)
                opciones.ConnectionTimeout = 10
                opciones.DefaultCommandTimeout = 30
                opciones.Keepalive = 60
                cx_MySQL_CentralAsyncALM.ConnectionString = opciones.ConnectionString
                cx_MySQL_CentralAsyncALM.Open()
                Using comando As New MySqlConnector.MySqlCommand("SET time_zone = 'America/Mexico_City';", cx_MySQL_CentralAsyncALM)
                    comando.CommandTimeout = 10
                    comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Test_MySQL_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Private Function Update_FotoSistema_CentralAsyncALM(ByVal Campo As String, ByVal Tabla As String, _
                                       ByVal IdCampo As String, ByVal IdValor As Object, _
                                       ByVal Imagen As Byte(), Optional ByVal confirmarFila As Boolean = False) As Boolean
        Dim cmdtext As String
        cmdtext = "UPDATE " & Tabla & " set " & Campo & "=?File where " & IdCampo & " = @id"
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(cmdtext, cx_MySQL_CentralAsyncALM)
                    cmm_Comando.CommandTimeout = 60
                    cmm_Comando.Parameters.AddWithValue("?File", Imagen)
                    cmm_Comando.Parameters.AddWithValue("@id", IdValor)
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                    If confirmarFila AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Update_FotoSistema_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Delete_CentralAsyncALM(ByVal Cadena As String, Optional ByVal claveReplica As Object = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_CentralAsyncALM)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_CentralAsyncALM) Then Return False
            If cx_MySQL_CentralAsyncALM.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_CentralAsyncALM)
                    If claveReplica IsNot Nothing Then cmm_Comando.Parameters.AddWithValue("@clave", claveReplica)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_CentralAsyncALM)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_CentralAsyncALM, "Delete_CentralAsyncALM", reloj)
                Return False
            End Try
        End SyncLock
    End Function


    '*****************************************************

    Public Function Insert_Central(ByVal query As String) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(query, cx_MySQL_Central)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Insert_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Insert_Central(ByVal NomTabla As String, ByVal ValorSET As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Insert into " & NomTabla & _
                 " SET " & ValorSET


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Central)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Insert_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Property cx_MySQL_Central() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_Central
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_Central = Value
        End Set

    End Property

    Private Shared Sub AgregarParametrosConsultaCentral(ByVal comando As MySqlConnector.MySqlCommand, ByVal valorFiltro As Object,
                                                        ByVal nombreParametro As String)
        Dim parametros As Dictionary(Of String, Object) = TryCast(valorFiltro, Dictionary(Of String, Object))
        If parametros IsNot Nothing Then
            For Each parametro As KeyValuePair(Of String, Object) In parametros
                comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
            Next
        ElseIf valorFiltro IsNot Nothing Then
            comando.Parameters.AddWithValue(nombreParametro, valorFiltro)
        End If
    End Sub

    Public Function tb_Recordset_MySQL_Central(ByVal Comando As String, Optional ByVal valorFiltro As Object = Nothing,
                                              Optional ByVal nombreParametro As String = "@guid", Optional descargaBinaria As Boolean = False) As Data.DataTable
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return Nothing
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return Nothing
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return Nothing
            End If
            Dim tabla As New DataTable()
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using comandoCentral As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_Central)
                    If descargaBinaria Then comandoCentral.CommandTimeout = 60
                    AgregarParametrosConsultaCentral(comandoCentral, valorFiltro, nombreParametro)
                    Using adaptador As New MySqlConnector.MySqlDataAdapter(comandoCentral)
                        adaptador.Fill(tabla)
                        RegistrarActividadCentral(cx_MySQL_Central)
                    End Using
                End Using
                Return tabla
            Catch ex As Exception
                tabla.Dispose()
                RegistrarErrorCentral(ex, cx_MySQL_Central, "tb_Recordset_MySQL_Central", reloj)
                Return Nothing
            End Try
        End SyncLock
    End Function

    Public Function Update_Central(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Central)
                    If parametros IsNot Nothing Then
                        For Each parametro As KeyValuePair(Of String, Object) In parametros
                            cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
                            If TypeOf parametro.Value Is Byte() Then cmm_Comando.CommandTimeout = 60
                        Next
                    End If
                    Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                    If parametros IsNot Nothing AndAlso filas <> 1 Then Return False
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Update_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Update_Central(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean
        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"


        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Central)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Update_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    Public Function Test_MySQL_Central(ByVal str_ConStr As String) As Boolean
        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return False
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                If cx_MySQL_Central.State = ConnectionState.Open Then Return True
                If cx_MySQL_Central.State <> ConnectionState.Closed Then cx_MySQL_Central.Close()
                Dim opciones As New MySqlConnector.MySqlConnectionStringBuilder(str_ConStr)
                opciones.ConnectionTimeout = 10
                opciones.DefaultCommandTimeout = 30
                opciones.Keepalive = 60
                cx_MySQL_Central.ConnectionString = opciones.ConnectionString
                cx_MySQL_Central.Open()
                Using comando As New MySqlConnector.MySqlCommand("SET time_zone = 'America/Mexico_City';", cx_MySQL_Central)
                    comando.CommandTimeout = 10
                    comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Test_MySQL_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function

    '*****************************************************

    Public Function Insert_local(ByVal NomTabla As String, ByVal ValorSET As String) As Boolean

        Dim Cadena As String = ""
        Cadena = "Insert into " & NomTabla & _
                 " SET " & ValorSET

        Dim cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_local)
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_local.State = ConnectionState.Closed Then cx_MySQL_local.Open()
            cmm_Comando.ExecuteNonQuery()
        Catch ex As Exception
            If cx_MySQL_local.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al insertar registro local: " & Cadena)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al insertar registro local: " & Cadena)
                Return False
            End If
            Return False
        End Try

        Return True

    End Function

    Public Property cx_MySQL_local() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_Local
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_Local = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_local(ByVal Comando As String, Optional ByVal claveServicio As Object = Nothing,
                                                   Optional ByRef lecturaCompleta As Boolean = False) As Data.DataTable
        lecturaCompleta = False

        Dim da_Adaptador As New MySqlConnector.MySqlDataAdapter
        Dim cmm_Comando As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_local)
        AgregarParametrosConsultaCentral(cmm_Comando, claveServicio, "@clave")
        Dim dt_DataTable As New System.Data.DataTable
        da_Adaptador.SelectCommand = cmm_Comando
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_local.State = ConnectionState.Closed Then cx_MySQL_local.Open()
            da_Adaptador.Fill(dt_DataTable)
            lecturaCompleta = True
        Catch ex As Exception
            If cx_MySQL_local.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al leer registro local: " & Comando)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al leer registro local: " & Comando)
            End If
        End Try

        Return dt_DataTable

    End Function

    Public Function Delete_Central(ByVal Cadena As String, Optional ByVal claveReplica As Object = Nothing) As Boolean

        If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
        SyncLock BloqueoCanal(cx_MySQL_Central)
            If Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Not CentralDisponible Then Return False
            If pruebasPendientes.ContainsKey(cx_MySQL_Central) Then Return False
            If cx_MySQL_Central.State <> ConnectionState.Open Then
                NotificarDesconexionCentral()
                Return False
            End If
            Dim reloj = System.Diagnostics.Stopwatch.StartNew()
            Try
                Using cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_Central)
                    If claveReplica IsNot Nothing Then cmm_Comando.Parameters.AddWithValue("@clave", claveReplica)
                    cmm_Comando.ExecuteNonQuery()
                    RegistrarActividadCentral(cx_MySQL_Central)
                End Using
                Return True
            Catch ex As Exception
                RegistrarErrorCentral(ex, cx_MySQL_Central, "Delete_Central", reloj)
                Return False
            End Try
        End SyncLock
    End Function


    Public Function Update_local(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean

        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"

        Dim cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_local)
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_local.State = ConnectionState.Closed Then cx_MySQL_local.Open()
            cmm_Comando.ExecuteNonQuery()
        Catch ex As Exception
            If cx_MySQL_local.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                Return False
            End If
        End Try
        Return True

    End Function

    Public Function Update_local(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing,
                                 Optional ByVal aceptarVariasFilas As Boolean = False) As Boolean

        Dim cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_local)
        If parametros IsNot Nothing Then
            For Each parametro As KeyValuePair(Of String, Object) In parametros
                cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
            Next
        End If
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_local.State = ConnectionState.Closed Then cx_MySQL_local.Open()
            Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
            If parametros IsNot Nothing AndAlso (filas <= 0 OrElse (Not aceptarVariasFilas AndAlso filas <> 1)) Then Return False
        Catch ex As Exception
            If cx_MySQL_local.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                    If parametros IsNot Nothing Then Return False
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                Return False
            End If

        End Try

        Return True

    End Function

    Public Function Update_Scripts_local(ByVal Cadena As String, ByRef error_s As String) As Boolean

        Dim cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_local)
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_local.State = ConnectionState.Closed Then cx_MySQL_local.Open()
            cmm_Comando.ExecuteNonQuery()
        Catch ex As Exception
            If cx_MySQL_local.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message)
                    error_s = ex.Message
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message)
                error_s = ex.Message
                Return False
            End If

        End Try

        Return True

    End Function

    Public Function Test_MySQL_local(ByVal str_ConStr As String) As Boolean

        Dim ciclo As Integer = 0
        Try

intenta_otravz:

            If cx_MySQL_local.State = ConnectionState.Open Then Return True
            cx_MySQL_local.ConnectionString = str_ConStr
            cx_MySQL_local.Open()
            cadenaLocalEstudios = str_ConStr
            Return True
        Catch ex As Exception

            ciclo = ciclo + 1
            If ciclo = 3 Then
                Return False
            End If
            GoTo intenta_otravz
            Return False
        End Try

    End Function

    ' Local Async ****************************************


    Public Property cx_MySQL_localAsync() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_LocalAsync
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_LocalAsync = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_localAsync(ByVal Comando As String, Optional ByVal idServicio As Long? = Nothing,
                                                  Optional ByRef lecturaCompleta As Boolean = False) As Data.DataTable

        lecturaCompleta = False
        Dim da_Adaptador As New MySqlConnector.MySqlDataAdapter
        Dim cmm_Comando As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_localAsync)
        If idServicio.HasValue Then cmm_Comando.Parameters.AddWithValue("@idServicio", idServicio.Value)
        Dim dt_DataTable As New System.Data.DataTable
        da_Adaptador.SelectCommand = cmm_Comando

        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_localAsync.State = ConnectionState.Closed Then cx_MySQL_localAsync.Open()
            da_Adaptador.Fill(dt_DataTable)
            lecturaCompleta = True

        Catch ex As Exception
            If cx_MySQL_localAsync.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al leer registro local Async: " & Comando)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al leer registro local Async: " & Comando)
            End If
        End Try

        Return dt_DataTable

    End Function

    Private Sub LimpiarReplicaProcesada(ByVal conexion As MySqlConnector.MySqlConnection, ByVal tablas As String,
                                       Optional ByVal excluir As Boolean = False)
        Dim sql As String = "DELETE FROM his_replica WHERE sinc = 0 AND tabla_afectada " &
                            If(excluir, "NOT IN (", "IN (") & tablas & ")"
        Try
            If conexion.State = ConnectionState.Closed Then conexion.Open()
            Using comando As New MySqlConnector.MySqlCommand(sql, conexion)
                comando.ExecuteNonQuery()
            End Using
        Catch ex As Exception
            AgregarLog(500, "Error al limpiar his_replica. " & ex.Message)
        End Try
    End Sub

    Public Function Update_localAsync(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean

        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"

        Dim cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_localAsync)
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_localAsync.State = ConnectionState.Closed Then cx_MySQL_localAsync.Open()
            cmm_Comando.ExecuteNonQuery()
        Catch ex As Exception
            If cx_MySQL_localAsync.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local Async: " & Cadena)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al actualizar registro local Async: " & Cadena)
                Return False
            End If
        End Try
        Return True

    End Function

    Public Function Update_localAsync(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing,
                                 Optional ByVal aceptarVariasFilas As Boolean = False) As Boolean
        Using cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_localAsync)
            If parametros IsNot Nothing Then
                For Each parametro As KeyValuePair(Of String, Object) In parametros
                    cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
                Next
            End If

            Dim ciclo As Integer = 0
            Try
intenta_otravz:
                If cx_MySQL_localAsync.State = ConnectionState.Closed Then cx_MySQL_localAsync.Open()
                Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                If parametros IsNot Nothing AndAlso (filas <= 0 OrElse (Not aceptarVariasFilas AndAlso filas <> 1)) Then Return False
            Catch ex As Exception
                If cx_MySQL_localAsync.State = ConnectionState.Closed Then
                    ciclo = ciclo + 1
                    If ciclo = 3 Then
                        AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                        If parametros IsNot Nothing Then Return False
                        Exit Try
                    End If
                    GoTo intenta_otravz
                Else
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local: " & Cadena)
                    Return False
                End If
            End Try
        End Using

        Return True
    End Function


    Public Function Test_MySQL_localAsync(ByVal str_ConStr As String) As Boolean

        Dim ciclo As Integer = 0
        Try

intenta_otravz:

            If cx_MySQL_localAsync.State = ConnectionState.Open Then Return True
            cx_MySQL_localAsync.ConnectionString = str_ConStr
            cx_MySQL_localAsync.Open()
            Return True
        Catch ex As Exception

            ciclo = ciclo + 1
            If ciclo = 3 Then
                Return False
            End If
            GoTo intenta_otravz
            Return False
        End Try

    End Function


    ' Local Async Almacen ****************************************


    Public Property cx_MySQL_localAsyncALM() As MySqlConnector.MySqlConnection
        Get
            Return cnn_MySQL_LocalAsyncALM
        End Get
        Set(ByVal Value As MySqlConnector.MySqlConnection)
            cnn_MySQL_LocalAsyncALM = Value
        End Set

    End Property

    Public Function tb_Recordset_MySQL_localAsyncALM(ByVal Comando As String,
                                                   Optional ByRef lecturaCompleta As Boolean = False) As Data.DataTable
        lecturaCompleta = False

        Dim da_Adaptador As New MySqlConnector.MySqlDataAdapter
        Dim cmm_Comando As New MySqlConnector.MySqlCommand(Comando, cx_MySQL_localAsyncALM)
        Dim dt_DataTable As New System.Data.DataTable
        da_Adaptador.SelectCommand = cmm_Comando
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then cx_MySQL_localAsyncALM.Open()
            da_Adaptador.Fill(dt_DataTable)
            lecturaCompleta = True
        Catch ex As Exception
            If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al leer registro local AsyncALM: " & Comando)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al leer registro local AsyncALM: " & Comando)
            End If
        End Try

        Return dt_DataTable

    End Function


    Public Function Update_localAsyncALM(ByVal NomTabla As String, ByVal ValorSET As String, ByVal CampoCond As String, ByVal ValorFiltro As String) As Boolean

        Dim Cadena As String = ""
        Cadena = "Update " & NomTabla & _
                 " SET " & ValorSET & _
                 " where " & CampoCond & _
                 " = '" & ValorFiltro & "'"

        Dim cmm_Comando As New MySqlConnector.MySqlCommand(Cadena, cx_MySQL_localAsyncALM)
        Dim ciclo As Integer = 0
        Try
intenta_otravz:
            If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then cx_MySQL_localAsyncALM.Open()
            cmm_Comando.ExecuteNonQuery()
        Catch ex As Exception
            If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then
                ciclo = ciclo + 1
                If ciclo = 3 Then
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local AsyncALM: " & Cadena)
                    Exit Try
                End If
                GoTo intenta_otravz
            Else
                AgregarLog(500, ex.Message & ", Error al actualizar registro local AsyncALM: " & Cadena)
                Return False
            End If
        End Try
        Return True

    End Function

    Public Function Update_localAsyncALM(ByVal Cadena As String, Optional ByVal parametros As Dictionary(Of String, Object) = Nothing,
                                 Optional ByVal aceptarVariasFilas As Boolean = False) As Boolean
        Using cmm_Comando As New Global.MySqlConnector.MySqlCommand(Cadena, cx_MySQL_localAsyncALM)
            If parametros IsNot Nothing Then
                For Each parametro As KeyValuePair(Of String, Object) In parametros
                    cmm_Comando.Parameters.AddWithValue(parametro.Key, parametro.Value)
                Next
            End If

            Dim ciclo As Integer = 0
            Try
intenta_otravz:
                If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then cx_MySQL_localAsyncALM.Open()
                Dim filas As Integer = cmm_Comando.ExecuteNonQuery()
                If parametros IsNot Nothing AndAlso (filas <= 0 OrElse (Not aceptarVariasFilas AndAlso filas <> 1)) Then Return False
            Catch ex As Exception
                If cx_MySQL_localAsyncALM.State = ConnectionState.Closed Then
                    ciclo = ciclo + 1
                    If ciclo = 3 Then
                        AgregarLog(500, ex.Message & ", Error al actualizar registro local AsyncALM: " & Cadena)
                        If parametros IsNot Nothing Then Return False
                        Exit Try
                    End If
                    GoTo intenta_otravz
                Else
                    AgregarLog(500, ex.Message & ", Error al actualizar registro local AsyncALM: " & Cadena)
                    Return False
                End If
            End Try
        End Using

        Return True
    End Function


    Public Function Test_MySQL_localAsyncALM(ByVal str_ConStr As String) As Boolean

        Dim ciclo As Integer = 0
        Try

intenta_otravz:

            If cx_MySQL_localAsyncALM.State = ConnectionState.Open Then Return True
            cx_MySQL_localAsyncALM.ConnectionString = str_ConStr
            cx_MySQL_localAsyncALM.Open()
            Return True
        Catch ex As Exception

            ciclo = ciclo + 1
            If ciclo = 3 Then
                Return False
            End If
            GoTo intenta_otravz
            Return False
        End Try

    End Function


#End Region

#Region "Form"

    Private Sub frmInterface_Resize(sender As Object, e As EventArgs) Handles Me.Resize

        If Me.WindowState = FormWindowState.Minimized Then
            Me.ShowInTaskbar = False
            HistoMedicRPA.ShowBalloonTip(2000, "HistoMedic activo", "La aplicación sigue ejecutándose", ToolTipIcon.Info)
        End If

    End Sub

    Private Sub frmMonitor_FormClosing(ByVal sender As Object, ByVal e As System.Windows.Forms.FormClosingEventArgs) Handles Me.FormClosing

        Me.WindowState = FormWindowState.Minimized

        e.Cancel = True

    End Sub

    Private Sub frmMomitor_Load(ByVal sender As System.Object, ByVal e As System.EventArgs) Handles MyBase.Load

        TimerReconexionCentral.AutoReset = False

        Me.Get_IpServidor()

        If Me.Conectar_Local() Then

            'SELECT ftp_usuario, ftp_password FROM cat_consultorio t;
            Dim tb_cat_consultorio As DataTable
            tb_cat_consultorio = tb_Recordset_MySQL_local("Select cClues, ftp_usuario, ftp_password, cSiglas from cat_consultorio")
            Me.CLUES = tb_cat_consultorio.Rows(0).Item("cClues").ToString
            Me.cSiglas = tb_cat_consultorio.Rows(0).Item("cSiglas").ToString

            Me.FTP_IP = "ftp://" & IpServidor & "/"
            Me.FTP_USUARIO = tb_cat_consultorio.Rows(0).Item("ftp_usuario").ToString
            Me.FTP_PASSWORD = tb_cat_consultorio.Rows(0).Item("ftp_password").ToString

            Interlocked.Exchange(robotActivo, 1)
            If Me.Conectar_Central(Me.CLUES) Then
                Me.Text = Me.Text & " " & Application.ProductVersion
                chkActivar.Checked = True

                'Proceso en segundo plano
                IniciarProcesosSP()
                Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.AddSeconds(60).Ticks)
            Else
                Me.Text = Me.Text & " " & Application.ProductVersion
                chkActivar.Checked = True
                Me.NotificarDesconexionCentral("No fue posible conectar al servidor central al inicio.")
            End If

        Else

            Application.ExitThread()

        End If

        load_init = False
        If Interlocked.CompareExchange(robotActivo, 0, 0) = 1 Then
            TimerReconexionCentral.Start()
            TimerCamas.Start()
        End If

    End Sub

    Private Sub HistoclinMonitor_MouseDoubleClick(ByVal sender As System.Object, ByVal e As System.Windows.Forms.MouseEventArgs) Handles HistoMedicRPA.MouseDoubleClick

        Me.AbrirApp()

    End Sub

    Private Sub AbrirApp()

        Me.Show()
        Me.WindowState = FormWindowState.Normal
        Me.ShowInTaskbar = True
        Me.BringToFront()
        Me.Activate()
        Me.Refresh()

    End Sub

    Private Sub MenuAbrir_Click(sender As Object, e As EventArgs) Handles MenuAbrir.Click

        AbrirApp()

        'Me.HistoMedicRPA.Visible = False
        'Me.Bounds = Me.RestoreBounds
        'Me.Show()
        'Me.WindowState = FormWindowState.Normal

        ''Me.Show()
        ''Me.WindowState = FormWindowState.Normal

    End Sub

    Private Sub MenuCerrar_Click(sender As Object, e As EventArgs) Handles MenuCerrar.Click

        Interlocked.Exchange(cerrandoRobot, 1)
        Interlocked.Exchange(robotActivo, 0)
        Me.TimerReconexionCentral.Stop()
        Me.TimerCamas.Stop()
        Me.TimerEnlace.Enabled = False
        Me.DetenerProcesoSP()
        cancelarCargaEstudios.Cancel()
        Application.ExitThread()

    End Sub

    Private Sub TimerSTP_Tick(sender As Object, e As EventArgs) Handles TimerEnlace.Tick

        Me.IniciarRutina()

    End Sub

    Private Sub chkActivar_CheckedChanged(sender As Object, e As EventArgs) Handles chkActivar.CheckedChanged

        If Me.chkActivar.Checked Then
            Interlocked.Exchange(robotActivo, 1)
            Me.TimerEnlace.Enabled = True
            Me.TimerCamas.Start()
            If Not load_init Then
                Interlocked.Exchange(proximaComprobacionCentralTicks, DateTime.UtcNow.Ticks)
                Me.ReiniciarProcesoSP()
                Me.TimerReconexionCentral.Start()
            End If

        Else
            Interlocked.Exchange(robotActivo, 0)
            Me.TimerReconexionCentral.Stop()
            Me.TimerCamas.Stop()
            Me.TimerEnlace.Enabled = False
            Me.DetenerProcesoSP()
        End If

    End Sub

    Private Sub TimerReconexionCentral_Elapsed(sender As Object, e As System.Timers.ElapsedEventArgs) Handles TimerReconexionCentral.Elapsed
        Try
            If load_init OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 Then Return
            If CentralDisponible Then ReiniciarProcesoSP()
            If DateTime.UtcNow.Ticks < Interlocked.Read(proximaComprobacionCentralTicks) Then Return
            If Interlocked.CompareExchange(comprobacionCentralActiva, 1, 0) <> 0 Then Return
            RevisarConexionCentral()
        Catch ex As Exception
            LogEventos.Escribir("[Central] No se pudo comprobar la conexión: " & ex.GetType().Name)
        Finally
            If Not load_init AndAlso Interlocked.CompareExchange(robotActivo, 0, 0) = 1 AndAlso Interlocked.CompareExchange(cerrandoRobot, 0, 0) = 0 Then TimerReconexionCentral.Start()
        End Try
    End Sub

#End Region

#Region "Registro Pacientes"

    Private Function AsignarNumeroExpediente() As String

        Dim NumeroExp As String
        Dim tb_exp As DataTable
        tb_exp = tb_Recordset_MySQL_local("Select iNumExpediente from tb_paciente where " & _
                                                 "ccvepaciente <> '' and iNumExpediente like '" & cSiglas & "%' order by iNumExpediente desc limit 2")
        If tb_exp.Rows.Count = 0 Then
            NumeroExp = cSiglas & "-000001"
            Return NumeroExp
        End If

        Dim txtTempNumExp As New TextBox
        txtTempNumExp.Text = tb_exp.Rows(0).Item(0).ToString
        Dim Inicio As Integer = Len(cSiglas) + 1
        Dim Longitud As Integer = Len(txtTempNumExp.Text) - Inicio
        txtTempNumExp.Select(Inicio, Longitud)

        Dim Consecutivo As Integer
        Consecutivo = CInt(txtTempNumExp.SelectedText)
        Consecutivo = Consecutivo + 1

        NumeroExp = cSiglas & "-" & Format(Consecutivo, "000000")

        Return NumeroExp

    End Function

    Private Function AsignarClavePaciente(tbcx_central As DataTable, row_i As Integer) As String

        Dim Paterno As String
        Dim Materno As String
        Dim Nombre1 As String
        Dim Nombre2 As String
        Dim FechaNacimiento As String

        Dim txtPaterno As New TextBox
        Dim txtMaterno As New TextBox
        Dim txtNombre As New TextBox
        Dim txtNacimiento As New TextBox

        Dim tb_temp_px As DataTable


        txtPaterno.Text = tbcx_central.Rows(row_i).Item("paterno").ToString
        txtMaterno.Text = tbcx_central.Rows(row_i).Item("materno").ToString
        txtNombre.Text = tbcx_central.Rows(row_i).Item("nombre").ToString
        txtNacimiento.Text = tbcx_central.Rows(row_i).Item("fecha_nacimiento").ToString

        txtPaterno.Select(0, 2)
        Paterno = txtPaterno.SelectedText

        txtMaterno.Select(0, 1)
        Materno = txtMaterno.SelectedText

        Dim i As Integer

        txtNombre.Select(0, 1)
        Nombre1 = txtNombre.SelectedText

        Try
            For i = 1 To Len(txtNombre.Text)
                txtNombre.Select(i, 1)
                If txtNombre.SelectedText = " " Then
                    txtNombre.Select(i + 1, 1)
                    Nombre2 = txtNombre.SelectedText
                    Exit For
                End If
            Next
        Catch ex As Exception
        End Try

        FechaNacimiento = Format(CDate(txtNacimiento.Text), "yyMMdd")
        Dim cvepaciente As String
        If Nombre2 = Nothing Then
            cvepaciente = Paterno & Materno & Nombre1 & FechaNacimiento

        Else
            cvepaciente = Paterno & Materno & Nombre1 & Nombre2 & FechaNacimiento

        End If
        tb_temp_px = tb_Recordset_MySQL_local("Select ccvepaciente from tb_paciente where " & _
                                                             "ccvepaciente = '" & cvepaciente & "'")
        If tb_temp_px.Rows.Count <> 0 Then
            Try
                For i = 2 To Len(txtNombre.Text)
                    txtNombre.Select(0, i)
                    Nombre1 = txtNombre.SelectedText
                    cvepaciente = Paterno & Materno & Nombre1 & FechaNacimiento
                    tb_temp_px = tb_Recordset_MySQL_local("Select ccvepaciente from tb_paciente where " & _
                                                          "ccvepaciente = '" & cvepaciente & "'")
                    If tb_temp_px.Rows.Count = 0 Then Exit For
                Next
            Catch ex As Exception
            End Try
        End If

        If Nombre2 = Nothing Then
            cvepaciente = Paterno & Materno & Nombre1 & FechaNacimiento
            Return cvepaciente
        Else
            cvepaciente = Paterno & Materno & Nombre1 & Nombre2 & FechaNacimiento
            Return cvepaciente
        End If

    End Function

    Private Function VincularPacienteCirugia(fila As DataRow, paciente As Integer) As Boolean
        Dim datos As New Dictionary(Of String, Object) From {{"@paciente", paciente}, {"@id", fila("Id")}, {"@unidad", Me.CLUES},
            {"@nombre", fila("nombre")}, {"@paterno", fila("paterno")}, {"@materno", fila("materno")}, {"@nacimiento", fila("fecha_nacimiento")}}
        Dim completa As Boolean
        Using local = tb_Recordset_MySQL_local("SELECT icvepaciente FROM tb_paciente WHERE icvepaciente=@paciente AND clues=@unidad " &
            "AND cnombre=TRIM(@nombre) AND cpriapellido=TRIM(@paterno) AND csegapellido=TRIM(COALESCE(@materno,'')) AND DATE(fchnac)=DATE(@nacimiento)", datos, completa)
            If Not completa OrElse local.Rows.Count <> 1 Then Return False
        End Using
        Return Update_Central("UPDATE ssf_cirugiascontrol SET paciente_id_local=@paciente WHERE Id=@id AND clues=@unidad AND sinc=0 " &
                              "AND COALESCE(paciente_id_local,0)=0 AND COALESCE(paciente_id,'') IN ('','0') " &
                              "AND nombre <=> @nombre AND paterno <=> @paterno AND materno <=> @materno AND fecha_nacimiento <=> @nacimiento", datos)
    End Function

    Private Function setPaciente(ByVal tbcx_central As DataTable, ByVal row_i As Integer, ByRef paciente_id As Integer) As Boolean


        Try

            Dim CvePaciente As String = ""
            Dim NumExp As String

            Dim tb_paciente As DataTable
            Dim paciente_id_local As Integer = 0
            Dim solicitud = Convert.ToInt32(tbcx_central.Rows(row_i)("Id"))
            If Not tbcx_central.Rows(row_i).IsNull("paciente_id_local") Then paciente_id_local = Convert.ToInt32(tbcx_central.Rows(row_i)("paciente_id_local"))
            Dim pendiente As Integer
            If pacientesPorVincular.TryGetValue(solicitud, pendiente) Then
                If paciente_id_local > 0 AndAlso paciente_id_local <> pendiente Then Return False
                If paciente_id_local = 0 Then
                    If Not VincularPacienteCirugia(tbcx_central.Rows(row_i), pendiente) Then Return False
                    paciente_id_local = pendiente
                End If
                pacientesPorVincular.Remove(solicitud)
            End If
            If paciente_id_local > 0 Then
                tb_paciente = tb_Recordset_MySQL_local("Select ccvepaciente, iNumExpediente from tb_paciente WHERE " & _
                                                        "icvepaciente = '" & paciente_id_local & "'")
                If tb_paciente.Rows.Count > 0 Then
                    CvePaciente = tb_paciente.Rows(0).Item("ccvepaciente").ToString
                    NumExp = tb_paciente.Rows(0).Item("iNumExpediente").ToString
                Else
                    Return False
                End If
            End If


            If CvePaciente = "" Then
                CvePaciente = AsignarClavePaciente(tbcx_central, row_i)
                NumExp = Me.AsignarNumeroExpediente
            End If


            ' DROP TABLE IF EXISTS `mirtheda_kayeli`.`ssf_cirugiascontrol`;
            'CREATE TABLE  `mirtheda_kayeli`.`ssf_cirugiascontrol` (
            '  `Id` int(10) unsigned NOT NULL AUTO_INCREMENT,
            '  `clues` varchar(255) DEFAULT NULL,
            '  `ccveusuario` varchar(95) DEFAULT NULL,
            '  `fchregistro` date DEFAULT NULL,
            '  `usuario_id` int(10) unsigned DEFAULT '0',
            '  `quirofano_id` int(10) unsigned DEFAULT '0',
            '  `fecha_cirugia` date DEFAULT NULL,
            '  `fecha_cirugia_hora_ini` time DEFAULT NULL,
            '  `fecha_cirugia_hora_fin` time DEFAULT '00:00:00',
            '  `duracion_cirugia` double DEFAULT '0',
            '  `cirugia` varchar(255) DEFAULT NULL,
            '  `paciente_id` varchar(45) DEFAULT NULL COMMENT 'ccvepaciente',
            '  `paciente` varchar(255) DEFAULT NULL,
            '  `nombre` varchar(95) DEFAULT NULL,
            '  `paterno` varchar(95) DEFAULT NULL,
            '  `materno` varchar(95) DEFAULT NULL,
            '  `fecha_nacimiento` date DEFAULT NULL,
            '  `doctor_id` varchar(45) DEFAULT NULL COMMENT 'ccvemedico',
            '  `sexo_id` int(10) unsigned DEFAULT '0',
            '  `sinc` int(10) unsigned DEFAULT NULL COMMENT '0 = en proceso de descarga\r\n1 = descargdo por el servidor',

            If paciente_id_local > 0 Then
                GoTo no_insertar
            End If

            Dim txtPaterno As New TextBox
            Dim txtMaterno As New TextBox
            Dim txtNombre As New TextBox
            Dim txtNacimiento As New TextBox
            txtPaterno.Text = tbcx_central.Rows(row_i).Item("paterno").ToString
            txtMaterno.Text = tbcx_central.Rows(row_i).Item("materno").ToString
            txtNombre.Text = tbcx_central.Rows(row_i).Item("nombre").ToString
            txtNacimiento.Text = tbcx_central.Rows(row_i).Item("fecha_nacimiento").ToString

            Dim sexo As String = ""
            If tbcx_central.Rows(row_i).Item("sexo_id").ToString = 2 Then
                sexo = "FEMENINO"
            Else
                sexo = "MASCULINO"
            End If

            Dim Edad As Integer
            Try
                Edad = Funciones.Calcula_EdadAbs_Int(CDate(txtNacimiento.Text))
            Catch ex As Exception
                Edad = 0
            End Try

            Dim Edad_str As String
            Try
                Edad_str = Funciones.Calcula_EdadActual_Str(CDate(txtNacimiento.Text))
            Catch ex As Exception
                Edad_str = ""
            End Try

            Dim cClasificacion As String = "L01"
            Dim tb_lista_precios As DataTable
            tb_lista_precios = tb_Recordset_MySQL_local("SELECT cClasificacion FROM cat_factorsocial2 where icvefactorsocial = 1")
            If tb_lista_precios.Rows.Count > 0 Then
                cClasificacion = tb_lista_precios.Rows(0).Item("cClasificacion").ToString
            End If

            Dim tb_temp_px As DataTable

            If Insert_local("tb_paciente", _
                            "clues = '" & Me.CLUES & "', " & _
                            "cempleo='', " & _
                            "nombre_completo='" & Trim(txtNombre.Text) & " " & Trim(txtPaterno.Text) & " " & Trim(txtMaterno.Text) & "', " & _
                            "cnombre='" & Trim(txtNombre.Text) & "', " & _
                            "cpriapellido='" & Trim(txtPaterno.Text) & "', " & _
                            "csegapellido='" & Trim(txtMaterno.Text) & "', " & _
                            "boolsexo='" & sexo & "', " & _
                            "fchnac='" & Format(CDate(txtNacimiento.Text), "yyyy-MM-dd") & "', " & _
                            "iEdad='" & Edad & "', " & _
                            "booltipo='PARTICULAR', " & _
                            "icvetipopaciente='1', " & _
                            "ccvemedico='histomedic_portal', " & _
                            "cCURP='', " & _
                            "cDomicilio='', " & _
                            "cEstadoCivil='', " & _
                            "cTipoSangre='', " & _
                            "cEscolaridad='', " & _
                            "cdscgrupoetnico='Ninguno', " & _
                            "cdscreligion='', " & _
                            "iCapacidadesDiferentes='0', " & _
                            "cNumExterior='', " & _
                            "cNumInterior='', " & _
                            "fchregistro = current_timestamp, " & _
                            "iNumExpediente='" & NumExp & "', " & _
                            "cEdad='" & Edad_str & "', " & _
                            "ccvepaciente='" & CvePaciente & "', " & _
                            "cLugarNacimiento='', " & _
                            "cNacionalidad='MEXICO', " & _
                            "cOcupPadre='', " & _
                            "cNomPadre='', " & _
                            "cOcupMadre='', " & _
                            "cNomMadre = '', " & _
                            "cConyuge = '', " & _
                            "cClasificacion = '" & cClasificacion & "'") Then

no_insertar:

                'ART-000001
                Dim largo As Integer = 0
                largo = Len(Me.cSiglas) + 2

                Dim largo2 As Integer = 0
                largo2 = Len(Me.cSiglas) + 1

                Update_local("UPDATE tb_paciente SET " & _
                                        "cFolio = (SELECT SUBSTRING(tb_paciente.iNumExpediente," & largo & ",10)), " & _
                                        "cNumEmpleado = (SELECT SUBSTRING(tb_paciente.iNumExpediente,1," & largo2 & ")) " & _
                                        "WHERE " & _
                                        "tb_paciente.ccvepaciente = '" & CvePaciente & "';")

                If paciente_id_local = 0 Then
                    tb_temp_px = tb_Recordset_MySQL_local("Select icvepaciente from tb_paciente " & _
                                                   "WHERE ccvepaciente = '" & CvePaciente & "'")
                    paciente_id = tb_temp_px.Rows(0).Item("icvepaciente").ToString

                    '== actualiza el id de paciente para no volverlo a regsitrar ===  ===  ===  ===  === 
                    pacientesPorVincular(solicitud) = paciente_id
                    If Not VincularPacienteCirugia(tbcx_central.Rows(row_i), paciente_id) Then Return False
                    pacientesPorVincular.Remove(solicitud)
                Else
                    paciente_id = paciente_id_local
                End If

                Dim tb_paciente2 As DataTable
                tb_paciente2 = tb_Recordset_MySQL_local("SELECT ccvepaciente FROM tb_paciente2 WHERE ccvepaciente = '" & CvePaciente & "' ")
                If tb_paciente2.Rows.Count = 0 Then
                    If Not Insert_local("tb_paciente2", _
                                        "clues = '" & Me.CLUES & "', " & _
                                        "ccvepaciente='" & CvePaciente & "', " & _
                                        "email='', " & _
                                        "cTelFax='', " & _
                                        "cTelFax2='', " & _
                                        "cEntidad='', " & _
                                        "cMunicipio='', " & _
                                        "cLocalidad='', " & _
                                        "cColonia='', " & _
                                        "tipo_asentamiento='COLONIA', " & _
                                        "tipo_vialidad='CALLE', " & _
                                        "cInstitucion='PUBLICO GENERAL', " & _
                                        "cSegPopClasif='PUBLICO GENERAL', " & _
                                        "clasificacion_social_id='1', " & _
                                        "cPoliza='', " & _
                                        "cCodigoPostal='', " & _
                                        "cObservaciones='REGISTRO ORIGINAL DESDE PORTAL HISTOMEDIC', " & _
                                        "cEdadAparente='', " & _
                                        "cSenasParticulares='', " & _
                                        "cMatriculaDesconocido='', " & _
                                        "cLengua='NINGUNA', " & _
                                        "cNomTutor='', " & _
                                        "cParentescoTutor='', " & _
                                        "MotivoNoRegistraCURP = '', " & _
                                        "fchPolizaIni=null, " & _
                                        "fchPolizaFin=null, " & _
                                        "iCoaseguro='0', " & _
                                        "iDeducible='0', " & _
                                        "fchRegistro=current_timestamp") Then
                        Return False
                        'Me.HisConectores.UploadFile_FTP(Me.CvePaciente, Descripciones.PacienteNumExpediente(Me.CvePaciente), _
                        '                                        Funciones.Calcula_FechaActual, Me.pbPaciente.Image, _
                        '                                        HistoMedicConectores.CARPETAS_FTP.TB_PACIENTE, "", "", 1, HisPropiedades.FTP_IP, HisPropiedades.FTP_USUARIO, HisPropiedades.FTP_PASSWORD)
                    End If
                End If


                'Me.InsertarHistoricoIdentificacion(Me.CvePaciente)

                Return True

            Else

                Return False

            End If
        Catch ex As Exception
            Return False
        End Try


    End Function

#End Region

#Region "Paquetes"

    ''' <summary>
    ''' Valida Precio de Venta y Envia correo de alerta de precios si el precio es mayor al costo.
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub notificarAlertaProductoCantidadFueraPaquete()

        Try

            Dim CvePaciente As String = ""
            Dim CveMaterial As String = ""
            Dim Cantidad_Unitario As Double = 0
            Dim CveUnidad_Unitario As String = ""
            Dim Descripcion As String = ""
            Dim paquete_id As Integer = 0
            Dim clues As String = ""

            Dim tb_paquetes_notificaciones As DataTable
            tb_paquetes_notificaciones = tb_Recordset_MySQL_local("Select * from tb_paquetes_notificaciones " & _
                                                                    "WHERE " & _
                                                                    "enviado = 0 LIMIT 10")

            If tb_paquetes_notificaciones.Rows.Count = 0 Then
                Exit Sub
            End If


            For i As Integer = 0 To tb_paquetes_notificaciones.Rows.Count - 1

                clues = tb_paquetes_notificaciones.Rows(i).Item("clues").ToString
                paquete_id = tb_paquetes_notificaciones.Rows(i).Item("paquete_id").ToString
                CvePaciente = tb_paquetes_notificaciones.Rows(i).Item("ccvepaciente").ToString
                CveMaterial = tb_paquetes_notificaciones.Rows(i).Item("ccvematerial").ToString
                Cantidad_Unitario = tb_paquetes_notificaciones.Rows(i).Item("cantidad_unitario").ToString
                CveUnidad_Unitario = tb_paquetes_notificaciones.Rows(i).Item("ccveunidad_unitario").ToString
                Descripcion = tb_paquetes_notificaciones.Rows(i).Item("descripcion").ToString

                'Unidad Médica : Data_Sucursal()
                'Datos de Paciente:	Data_Paciente
                'Datos de Paquete:	Data_Paquete
                'Datos Producto o Cant. Agregado(a) Fuera Pqt.:	Data_Producto
                'ALTER TABLE `histoclin`.`cat_consultorio` ADD COLUMN `email_alerta_paquetes` VARCHAR(95) AFTER `MensajeCemaAlertaPaquete`;

                Dim cat_consultorio As DataTable
                cat_consultorio = tb_Recordset_MySQL_local("Select MensajeCemaAlertaPaquete, cNombreAbreviado, email_alerta_paquetes from cat_consultorio where cCLUES = '" & clues & "'")

                Dim Mensaje As String = cat_consultorio.Rows(0).Item("MensajeCemaAlertaPaquete").ToString
                Mensaje = Mensaje.Replace("Encabezado_1", cat_consultorio.Rows(0).Item("cNombreAbreviado").ToString)
                'Mensaje = Mensaje.Replace("Encabezado_2", cat_consultorio.Rows(0).Item("cEncabezadoSria").ToString)
                Mensaje = Mensaje.Replace("Data_Sucursal", cat_consultorio.Rows(0).Item("cNombreAbreviado").ToString)
                Mensaje = Mensaje.Replace("Data_Paciente", getPacienteNombreCompletoFromClave(CvePaciente))

                Dim paquete As DataTable
                paquete = Me.getPaquete(paquete_id)

                Dim paquete_str As String = ""
                paquete_str = "Folio: " & paquete.Rows(0).Item("folio").ToString & ", Paquete: " & paquete.Rows(0).Item("paquete").ToString
                Mensaje = Mensaje.Replace("Data_Paquete", paquete_str)

                Dim producto_str As String = ""
                producto_str = "Clave: " & CveMaterial & ",  Cantidad Agregada: " & Cantidad_Unitario & ",  Unidad: " & Me.cdscUnidadMedida(CveUnidad_Unitario) & ",  Producto/Servicio: " & Descripcion

                Mensaje = Mensaje.Replace("Data_Producto", producto_str)

                If cat_consultorio.Rows(0).Item("email_alerta_paquetes").ToString <> "" Then
                    If EnviarCorreos.EnviarNotificacionGeneral("ALERTA PRODUCTO O CANTIDAD FUERA DE PAQUETE", _
                                                           Trim(cat_consultorio.Rows(0).Item("email_alerta_paquetes").ToString), _
                                                          "Reporte de Producto o Cantidad Fuera de Paquete", _
                                                           Mensaje) Then
                        Update_local("tb_paquetes_notificaciones", _
                                     "enviado = 1", _
                                     "id", tb_paquetes_notificaciones.Rows(i).Item("id").ToString)

                    End If
                Else
                    Update_local("tb_paquetes_notificaciones", _
                                 "enviado = 1", _
                                 "id", tb_paquetes_notificaciones.Rows(i).Item("id").ToString)
                End If

                If paquete.Rows(0).Item("correo_notifica").ToString <> "" Then
                    If EnviarCorreos.EnviarNotificacionGeneral("ALERTA PRODUCTO O CANTIDAD FUERA DE PAQUETE", _
                                                           Trim(paquete.Rows(0).Item("correo_notifica").ToString), _
                                                          "Reporte de Producto o Cantidad Fuera de Paquete", _
                                                           Mensaje) Then

                    End If
                End If

            Next

        Catch ex As Exception
            AgregarLog(500, ex.Message & ", Error desconocdio en notificarAlertaProductoCantidadFueraPaquete.")
        End Try

    End Sub

    Private Function getPaquete(ByVal paquete_id As Integer) As DataTable

        Dim tb_temp As DataTable
        Try
            tb_temp = tb_Recordset_MySQL_local("SELECT p.*, cat_convenios.cdscconvenio as convenio, cat_convenios.cTelefono as telefono_notifica, cat_convenios.email as correo_notifica FROM " & _
                                                       "tb_paquete p " & _
                                                       "LEFT JOIN cat_convenios ON (cat_convenios.icveconvenio = p.convenio_id) " & _
                                                       "where p.id = '" & paquete_id & "'")

            Return tb_temp
        Catch ex As Exception
            Return tb_temp
        End Try

        Return tb_temp

    End Function

    Private Function cdscUnidadMedida(ByVal ccveunidad As String) As String

        Dim tb_temp As DataTable
        tb_temp = tb_Recordset_MySQL_local("Select cdscUnidadMedida from cat_unidades where " & _
                                           "ccveunidad = '" & ccveunidad & "'")
        Try
            Return tb_temp.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return "pza"
        End Try

        Return "pza"

    End Function

#End Region

#Region "Carga automática de camas"
    Private Sub TimerCamas_Tick(sender As Object, e As EventArgs) Handles TimerCamas.Tick
        If load_init OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 OrElse Interlocked.CompareExchange(cerrandoRobot, 0, 0) <> 0 Then Return
        TimerCamas.Stop()
        Try
            Cargar_Costo_Dias_Cama_Hosp()
        Catch ex As Exception
            LogEventos.Escribir("Camas: error al ejecutar la carga. " & ex.Message)
        Finally
            TimerCamas.Enabled = Interlocked.CompareExchange(robotActivo, 0, 0) = 1 AndAlso Interlocked.CompareExchange(cerrandoRobot, 0, 0) = 0
        End Try
    End Sub

    ''' <summary>
    ''' Carga los periodos de 24 horas pendientes de pacientes actualmente hospitalizados.
    ''' TimerCamas la ejecuta cada cinco minutos; no depende del servidor central.
    ''' Usa la cama y lista vigentes, respeta paquetes e IVA y reconoce cargos de cualquier usuario.
    ''' </summary>
    Private Sub Cargar_Costo_Dias_Cama_Hosp()
        ' 1. La configuración autoriza la carga. Si está desactivada, salir sin registrar eventos.
        If Funciones.getValorConfiguracion("ACTIVAR_REGISTRO_AUTOMATICO_CAMAS") <> "1" Then Return
        If cx_MySQL_local.State <> ConnectionState.Open Then Throw New InvalidOperationException("La conexión local no está disponible.")
        ' Mismo hilo y conexión del formulario; sin reintentos de INSERT ni tablas auxiliares.
        Using cmd As New MySqlConnector.MySqlCommand("SELECT NOW()", cx_MySQL_local), pacientes As New DataTable()
            Dim ahora As DateTime = CDate(cmd.ExecuteScalar())
            ' 2. Solo hospitalizados vigentes. LEFT JOIN permite informar camas sin material, en vez de omitirlas silenciosamente.
            cmd.CommandText = "SELECT r.Id,r.ccvepaciente,r.icvecama,r.cdscareaafectada,m.ccvematerial,m.cDescripcion," &
                "m.icveclave,m.ccveunidad,m.ccveanterior,m.iPrecioPublicoOficial,m.iSujetoCatalogoOficial,m.iExcentoIVA," &
                "m.productos_paquete_id,pr.iPrecio AS precio_lista " &
                "FROM tb_urg_recepcion r INNER JOIN cat_servicios s ON s.cdscservicio=r.cdscareaafectada " &
                "LEFT JOIN cat_camas c ON c.icvecama=r.icvecama LEFT JOIN tb_materiales m ON m.ccvematerial=c.ccvematerial " &
                "LEFT JOIN tb_paciente p ON p.ccvepaciente=r.ccvepaciente " &
                "LEFT JOIN cat_factorsocial2 f ON f.cClasificacion=p.cClasificacion " &
                "LEFT JOIN tb_materiales_precios pr ON pr.ccvematerial=m.ccvematerial AND pr.lista_precios_id=f.icvefactorsocial " &
                "WHERE r.iEgresado=0 AND r.icvecama>0 AND s.cdscareaafectada='HOSPITALIZACION' " &
                "AND s.cdscservicio NOT IN ('UTQ','QUIROFANO','RECUPERACION')"
            Using adaptador As New MySqlConnector.MySqlDataAdapter(cmd)
                adaptador.Fill(pacientes)
            End Using
            For Each fila As DataRow In pacientes.Rows
                Dim cuenta As String = ""
                Dim recalcular As Boolean = False
                Try
                    Dim paciente As String = CStr(fila("ccvepaciente"))
                    If pacientes.Rows.Cast(Of DataRow)().Count(Function(r) CStr(r("ccvepaciente")) = paciente) <> 1 Then
                        Throw New InvalidOperationException("Recepción, cama o precio duplicado para el paciente.")
                    End If
                    cuenta = NumCuentaPaciente(paciente, CInt(fila("icvecama")))
                    If String.IsNullOrWhiteSpace(cuenta) Then Throw New InvalidOperationException("El paciente no tiene una cuenta hospitalaria abierta.")
                    If IsDBNull(fila("ccvematerial")) OrElse String.IsNullOrWhiteSpace(CStr(fila("ccvematerial"))) Then
                        Throw New InvalidOperationException("La cama " & CInt(fila("icvecama")).ToString() & " no tiene un producto/servicio válido relacionado en cat_camas y tb_materiales.")
                    End If
                    ' 3. Primer ingreso a hospitalización del bloque continuo: traslados de hasta seis horas no lo reinician.
                    '    Urgencias previas no cuentan; los servicios intermedios no detienen el reloj ya iniciado.
                    '    Si es el primer ingreso y no hay antecedentes, se usa la fecha de la recepción actual.
                    '    Una nota de egreso anticipada no detiene el cálculo ni la carga si iEgresado sigue en cero.
                    Dim ingreso As DateTime = Funciones.Get_FechaHoraIngresoHospitalario(paciente, CInt(fila("Id")))
                    If ingreso > ahora Then Throw New InvalidOperationException("La fecha de ingreso es futura.")
                    cmd.Parameters.Clear()
                    cmd.Parameters.AddWithValue("@cuenta", cuenta)
                    cmd.Parameters.AddWithValue("@paciente", paciente)
                    ' La cuenta debe estar abierta y permitir cargos automáticos; NULL tampoco autoriza la carga.
                    cmd.CommandText = "SELECT CASE WHEN COUNT(*)=1 THEN MAX(icveticketec) ELSE NULL END FROM tb_ticketsec " &
                        "WHERE cNumTicketec=@cuenta AND ccvepaciente=@paciente AND cEstatus='ABIERTO' AND desactivar_cargos_automaticos=0"
                    Dim idCuenta As Object = cmd.ExecuteScalar()
                    If idCuenta Is Nothing OrElse IsDBNull(idCuenta) Then Throw New InvalidOperationException("La cuenta no está abierta, no permite cargos automáticos o no es inequívoca.")
                    cmd.Parameters.AddWithValue("@idCuenta", CInt(idCuenta))
                    cmd.Parameters.AddWithValue("@recepcion", CInt(fila("Id")))
                    cmd.Parameters.AddWithValue("@cama", CInt(fila("icvecama")))
                    cmd.Parameters.AddWithValue("@material", CStr(fila("ccvematerial")))
                    cmd.Parameters.AddWithValue("@grupo", If(IsDBNull(fila("productos_paquete_id")), 0, CInt(fila("productos_paquete_id"))))
                    cmd.Parameters.AddWithValue("@inicio", ingreso)
                    cmd.Parameters.AddWithValue("@fin", ingreso.AddDays(1))
                    cmd.Parameters.AddWithValue("@paquete", 0)
                    cmd.Parameters.AddWithValue("@fuera", 0D)
                    cmd.Parameters.AddWithValue("@cubierta", 0D)
                    cmd.Parameters.AddWithValue("@precioFuera", 0D)
                    cmd.Parameters.AddWithValue("@precioCubierto", 0D)
                    cmd.Parameters.AddWithValue("@clues", Me.CLUES)
                    cmd.Parameters.AddWithValue("@descripcion", CStr(fila("cDescripcion")))
                    cmd.Parameters.AddWithValue("@clave", CInt(fila("icveclave")))
                    cmd.Parameters.AddWithValue("@unidad", CStr(fila("ccveunidad")))
                    cmd.Parameters.AddWithValue("@anterior", If(IsDBNull(fila("ccveanterior")), "", CStr(fila("ccveanterior"))))
                    cmd.Parameters.AddWithValue("@publico", CDec(fila("iPrecioPublicoOficial")))
                    cmd.Parameters.AddWithValue("@oficial", CInt(fila("iSujetoCatalogoOficial")))
                    cmd.Parameters.AddWithValue("@iva", CStr(fila("iExcentoIVA")))
                    cmd.Parameters.AddWithValue("@servicio", CStr(fila("cdscareaafectada")))
                    cmd.Parameters.AddWithValue("@dx", Get_DxNumTicketEstadoCuenta(cuenta))
                    ' 4. El primer periodo (índice cero) se cobra al ingreso. Cada ventana incluye su inicio y excluye el siguiente.
                    '    Recorrer desde el primero recupera los faltantes; cualquier cargo previo de cama evita repetir el periodo.
                    Dim periodos As Integer = CInt((ahora.Ticks - ingreso.Ticks) \ TimeSpan.TicksPerDay)
                    cmd.Parameters.AddWithValue("@ingreso", ingreso)
                    cmd.Parameters.AddWithValue("@diasFacturables", periodos + 1)
                    For periodo As Integer = 0 To periodos
                        cmd.Parameters("@inicio").Value = ingreso.AddDays(periodo)
                        cmd.Parameters("@fin").Value = ingreso.AddDays(periodo + 1)
                        ' Solo productos relacionados a cat_camas son cargos de cama; otros productos también pueden tener icvecama asignado.
                        ' Cualquier cama y usuario cubren el periodo, incluso cargos fraccionados de paquete.
                        ' Si ya hay un registro, las diferencias las corrige el usuario; no completar cargos automáticamente.
                        cmd.CommandText = "SELECT COUNT(*) FROM tb_ticketsec_detalle d " &
                            "WHERE (d.icveticketec=@idCuenta OR d.cNumTicketEC=@cuenta) AND d.fchregistro>=@inicio AND d.fchregistro<@fin " &
                            "AND EXISTS(SELECT 1 FROM cat_camas c WHERE c.ccvematerial=d.ccvematerial)"
                        If CInt(cmd.ExecuteScalar()) > 0 Then Continue For
                        ' Los días cobrados por adelantado también cubren la estancia, aunque compartan ventana de captura.
                        ' Sumar cantidades evita contar dos veces un día dividido entre paquete y cargo particular.
                        cmd.CommandText = "SELECT COALESCE(SUM(d.iCantidad),0) FROM tb_ticketsec_detalle d " &
                            "WHERE (d.icveticketec=@idCuenta OR d.cNumTicketEC=@cuenta) AND d.fchregistro>=@ingreso " &
                            "AND EXISTS(SELECT 1 FROM cat_camas c WHERE c.ccvematerial=d.ccvematerial)"
                        If CDec(cmd.ExecuteScalar()) + 1D > periodos + 1 Then Exit For
                        If IsDBNull(fila("precio_lista")) Then Throw New InvalidOperationException("No existe precio para la lista del paciente.")
                        Dim precio As Decimal = CDec(fila("precio_lista"))
                        If precio < 0 Then Throw New InvalidOperationException("El precio de la cama es negativo.")
                        ' 5. El importe de lista se convierte a base sin IVA únicamente cuando el material está gravado.
                        Dim factor As Decimal = 1D
                        If CStr(fila("iExcentoIVA")) = "I" Then
                            cmd.CommandText = "SELECT CASE WHEN COUNT(*)=1 THEN MAX(iFactor) ELSE NULL END FROM cat_impuestos WHERE iVigente=1"
                            Dim impuesto As Object = cmd.ExecuteScalar()
                            If impuesto Is Nothing OrElse IsDBNull(impuesto) OrElse CDec(impuesto) <= 0 Then Throw New InvalidOperationException("No existe un factor de IVA vigente inequívoco.")
                            factor = CDec(impuesto)
                        End If
                        cmd.CommandText = "SELECT CASE WHEN COUNT(*)>1 THEN -1 ELSE COALESCE(MAX(paquete_id),0) END FROM tb_paciente_paquete WHERE ccvepaciente=@paciente AND estatus=0"
                        Dim paquete As Integer = CInt(cmd.ExecuteScalar())
                        If paquete < 0 Then Throw New InvalidOperationException("El paciente tiene más de un paquete activo.")
                        cmd.Parameters("@paquete").Value = paquete
                        ' 6. La cobertura disponible del paquete depende del consumo acumulado por material o grupo.
                        '    Un día puede dividirse en una parte cubierta y otra con cargo fuera del paquete.
                        Dim cubierta As Decimal = 0D
                        If paquete > 0 Then
                            Dim autorizada As Decimal = 0D
                            cmd.CommandText = "SELECT MIN(iCantidad),MAX(iCantidad) FROM tb_paquete_detalle WHERE paquete_id=@paquete " &
                                "AND ((@grupo=0 AND ccvematerial=@material) OR (@grupo>0 AND productos_paquete_id=@grupo))"
                            Using lector As MySqlConnector.MySqlDataReader = cmd.ExecuteReader()
                                If lector.Read() AndAlso Not lector.IsDBNull(0) Then
                                    autorizada = CDec(lector.GetValue(0))
                                    If autorizada < 0 OrElse autorizada <> CDec(lector.GetValue(1)) Then Throw New InvalidOperationException("Cantidad de cama ambigua en el paquete.")
                                End If
                            End Using
                            cmd.CommandText = "SELECT COALESCE(SUM(d.iCantidad),0) FROM tb_ticketsec_detalle d INNER JOIN tb_materiales m ON m.ccvematerial=d.ccvematerial " &
                                "WHERE d.cNumTicketEC=@cuenta AND ((@grupo=0 AND d.ccvematerial=@material) OR (@grupo>0 AND m.productos_paquete_id=@grupo))"
                            cubierta = Math.Max(0D, Math.Min(1D, autorizada - CDec(cmd.ExecuteScalar())))
                        End If
                        Dim fuera As Decimal = 1D - cubierta
                        Dim precioFuera As Decimal = Math.Round(Math.Round(precio * fuera, 2) / factor, 2)
                        cmd.Parameters("@cubierta").Value = cubierta
                        cmd.Parameters("@fuera").Value = fuera
                        cmd.Parameters("@precioFuera").Value = precioFuera
                        cmd.Parameters("@precioCubierto").Value = Math.Round(Math.Round(precio * cubierta, 2) / factor, 2)
                        ' 7. Una sola sentencia inserta el día y sus posibles dos partes; revalida ingreso, cuenta y cargos previos.
                        '    fchregistro=@inicio identifica el periodo recuperado. No reintentar INSERT ante errores de comunicación.
                        cmd.CommandText = "INSERT INTO tb_ticketsec_detalle (clues,icveticketec,cNumTicketEC,iCantidad,cDescripcion,ccvematerial,icveclave,icvecama," &
                            "cCodigoBarras,ccveanterior,ccveunidad,iPrecioVenta,iPrecioPublico,iPrecioSujetoCatOficial,cExentoIVA,cNumLote,iDescuento," &
                            "cDoctoAbono,cdscareaafectada,icvdiagnostico,iCubreSP,ccvematerial_cubresp,fchregistro,motivo_registro_manual,ccveusuario) " &
                            "SELECT @clues,@idCuenta,@cuenta,parte.cantidad,@descripcion,@material,@clave,@cama,@material,@anterior,@unidad,parte.precio," &
                            "@publico,@oficial,@iva,'',0,'',@servicio,@dx,parte.paquete,'',@inicio,'','servidor' " &
                            "FROM tb_urg_recepcion r INNER JOIN cat_servicios s ON s.cdscservicio=r.cdscareaafectada " &
                            "INNER JOIN cat_camas c ON c.icvecama=r.icvecama INNER JOIN tb_materiales m ON m.ccvematerial=c.ccvematerial " &
                            "INNER JOIN tb_ticketsec e ON e.icveticketec=@idCuenta AND e.cNumTicketec=@cuenta AND e.ccvepaciente=r.ccvepaciente " &
                            "INNER JOIN (SELECT @fuera cantidad,@precioFuera precio,0 paquete UNION ALL SELECT @cubierta,@precioCubierto,@paquete) parte ON parte.cantidad>0 " &
                            "LEFT JOIN tb_ticketsec_detalle previo ON (previo.icveticketec=@idCuenta OR previo.cNumTicketEC=@cuenta) AND previo.fchregistro>=@ingreso " &
                            "LEFT JOIN (SELECT DISTINCT ccvematerial FROM cat_camas) cama_previa ON cama_previa.ccvematerial=previo.ccvematerial " &
                            "WHERE r.Id=@recepcion AND r.ccvepaciente=@paciente AND r.iEgresado=0 AND r.icvecama=@cama AND m.ccvematerial=@material " &
                            "AND s.cdscareaafectada='HOSPITALIZACION' AND s.cdscservicio NOT IN ('UTQ','QUIROFANO','RECUPERACION') AND e.cEstatus='ABIERTO' AND e.desactivar_cargos_automaticos=0 " &
                            "GROUP BY r.Id,parte.cantidad,parte.precio,parte.paquete " &
                            "HAVING SUM(CASE WHEN cama_previa.ccvematerial IS NOT NULL AND previo.fchregistro>=@inicio AND previo.fchregistro<@fin THEN 1 ELSE 0 END)=0 " &
                            "AND SUM(CASE WHEN cama_previa.ccvematerial IS NOT NULL THEN COALESCE(previo.iCantidad,0) ELSE 0 END)+1<=@diasFacturables"
                        recalcular = True ' También recalcular si se pierde la respuesta después de persistir el cargo.
                        Dim insertados As Integer = cmd.ExecuteNonQuery()
                        If insertados = 0 Then Exit For
                        LogEventos.Escribir("Camas: cargo insertado en cuenta " & cuenta & ", periodo " & ingreso.AddDays(periodo).ToString("yyyy-MM-dd HH:mm:ss") & ".")
                        If paquete > 0 AndAlso fuera > 0 AndAlso precioFuera > 0 Then
                            cmd.CommandText = "INSERT INTO tb_paquetes_notificaciones (clues,paquete_id,ccvepaciente,ccvematerial,descripcion,cantidad_unitario,ccveunidad_unitario,enviado) " &
                                "VALUES (@clues,@paquete,@paciente,@material,@descripcion,@fuera,@unidad,0)"
                            cmd.ExecuteNonQuery()
                        End If
                    Next
                Catch ex As Exception
                    LogEventos.Escribir("Camas: error en cuenta " & cuenta & ". " & ex.Message)
                Finally
                    ' 8. Recalcular una vez por cuenta al finalizar, incluso si la respuesta de una inserción fue incierta.
                    If recalcular Then
                        Try
                            Funciones.RecalcularTotales(cuenta)
                        Catch ex As Exception
                            LogEventos.Escribir("Camas: error al recalcular cuenta " & cuenta & ". " & ex.Message)
                        End Try
                    End If
                End Try
            Next
        End Using
    End Sub
#End Region

#Region "Procesos Estados de Cuenta"

    Private Function NumCuentaPaciente(ByVal cvepaciente As String, icvecama As Integer) As String

        Dim tb_ticketsec As DataTable
        tb_ticketsec = Me.tb_Recordset_MySQL_local("Select cNumTicketec from tb_ticketsec where " & _
                                                   "cNumTicketec Like 'EC-H-%' and " & _
                                                   "ccvepaciente = '" & cvepaciente & "' and " & _
                                                   "cEstatus = 'ABIERTO'")

        If tb_ticketsec.Rows.Count = 0 Then
            Return ""
        End If

        Try
            Return tb_ticketsec.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return ""
        End Try

        Return ""


    End Function

    Private Function Get_tb_materiales(ByVal ccvematerial As String) As DataTable

        Dim tb_materiales As DataTable
        tb_materiales = Me.tb_Recordset_MySQL_local("Select * " & _
                                                    "from tb_materiales where ccvematerial = '" & ccvematerial & "'")
        Try
            Return tb_materiales
        Catch ex As Exception
            Return tb_materiales
        End Try

        Return tb_materiales

    End Function

    Private Function Get_DxNumTicketEstadoCuenta(ByVal NumCuenta As String) As String

        Dim tb_folio As DataTable
        tb_folio = tb_Recordset_MySQL_local("SELECT icvdiagnostico FROM tb_ticketsec_detalle where " & _
                                            "cNumTicketEC = '" & NumCuenta & "' order by icveticketecdetalle desc limit 1")

        If tb_folio.Rows.Count > 0 Then
            Return tb_folio.Rows(0).Item(0).ToString
        End If

        Return ""

    End Function

    Private Function Material_icveClaveCobro(ByVal cvematerial As String) As Integer

        Dim tb As DataTable
        tb = tb_Recordset_MySQL_local("Select icveclave from tb_materiales where " & _
                                   "ccvematerial = '" & cvematerial & "'")
        Try
            Return tb.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return 0
        End Try

        Return 0

    End Function

    Private Function Get_Dx_NumTicketEstadoCuenta(NumCuenta As String) As String

        Dim tb_folio As DataTable
        tb_folio = tb_Recordset_MySQL_local("SELECT icvdiagnostico FROM tb_ticketsec_detalle where " & _
                                                    "cNumTicketEC = '" & NumCuenta & "' order by icveticketecdetalle desc limit 1")

        If tb_folio.Rows.Count > 0 Then
            Return tb_folio.Rows(0).Item(0).ToString
        End If

        Return ""

    End Function

    Private Function Material_CveUnidadMedida(ByVal ccvematerial As String) As String

        Dim tb As DataTable
        tb = tb_Recordset_MySQL_local("Select ccveunidad from tb_materiales where " & _
                                           "ccvematerial = '" & ccvematerial & "'")
        Try
            Return tb.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return ""
        End Try

        Return ""

    End Function

    ''' <summary>
    ''' Muestra la Descripcion y Presentacion del material concatenados.
    ''' </summary>
    ''' <param name="ccvematerial"></param>
    ''' <returns></returns>
    ''' <remarks></remarks>
    Private Function MaterialDescripcion(ByVal ccvematerial As String) As String

        Dim proveedor As DataTable
        proveedor = tb_Recordset_MySQL_local("Select cDescripcion  " & _
                                             "from tb_materiales where ccvematerial = '" & ccvematerial & "'")
        Try
            Dim Desc As String
            Return Trim(proveedor.Rows(0).Item(0).ToString)
            'Return Trim(Desc)
        Catch ex As Exception
            Return ""
        End Try

        Return ""

    End Function

    Private Function Material_CveAnterior(ByVal ccvematerial As String) As String

        Dim tb As DataTable
        tb = tb_Recordset_MySQL_local("Select ccveanterior from tb_materiales where " & _
                                           "ccvematerial = '" & ccvematerial & "'")
        Try
            Return tb.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return ""
        End Try

        Return ""

    End Function

    Private Function Material_SujetoCostoOficial(ByVal ccvematerial As String) As Integer

        Dim tb As DataTable
        tb = tb_Recordset_MySQL_local("Select iSujetoCatalogoOficial from tb_materiales where " & _
                                           "ccvematerial = '" & ccvematerial & "'")
        Try
            Return tb.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return 0
        End Try

        Return 0

    End Function

    Private Function Material_ExentoIVA(ByVal ccvematerial As String) As String

        Dim tb_materiales As DataTable
        tb_materiales = tb_Recordset_MySQL_local("Select iExcentoIVA " & _
                                                  "from tb_materiales where ccvematerial = '" & ccvematerial & "'")
        Try
            Return tb_materiales.Rows(0).Item(0).ToString
        Catch ex As Exception
            Return "X"
        End Try

        Return "X"

    End Function

    Private Function PacienteListaPrecios(ByVal ccvepaciente As String) As String

        If ccvepaciente = "" Then
            Return 1
        End If

        Dim tb As DataTable
        tb = tb_Recordset_MySQL_local("Select cat_factorsocial2.icvefactorsocial as lista_precios from tb_paciente " & _
                                              "INNER JOIN cat_factorsocial2 ON (cat_factorsocial2.cClasificacion = tb_paciente.cClasificacion) " & _
                                              "where " & _
                                              "ccvepaciente = '" & ccvepaciente & "'")
        Try
            Return tb.Rows(0).Item("lista_precios").ToString
        Catch ex As Exception
            Return 1
        End Try

        Return 1

    End Function

#End Region

#Region "Importar"


    ''' <summary>
    ''' Descarga cambios del portal solicitados con sinc_system.
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub ImportarTablasPortal()
        Dim tablas As String() = GetQuery_TablasPortal()
        Dim triggersValidados As Boolean = False

        For Each tabla As String In tablas
            Dim ultimoId As Long
            ultimoIdDescargaPortal.TryGetValue(tabla, ultimoId)
            Using pendientes As DataTable = tb_Recordset_MySQL_Central(
                "SELECT * FROM " & tabla & " WHERE sinc_system = 1 AND guid_system IS NOT NULL " &
                "AND TRIM(guid_system) <> '' AND id > @id ORDER BY id LIMIT 50", ultimoId, "@id")
                If pendientes Is Nothing Then Exit Sub
                If pendientes.Rows.Count = 0 Then
                    ultimoIdDescargaPortal(tabla) = 0
                    Continue For
                End If
                If Not triggersValidados Then
                    If Not ValidarTriggersDescargaPortal(tablas) Then
                        LogEventos.Escribir("ImportarTablasPortal: falta la protección contra reenvíos en los triggers locales.")
                        Return
                    End If
                    triggersValidados = True
                End If
                For Each pendiente As DataRow In pendientes.Rows
                    If Not CentralDisponible OrElse Interlocked.CompareExchange(robotActivo, 0, 0) = 0 Then Return
                    Dim referencia As String = tabla & ", ID portal " & pendiente("id").ToString()
                    Try
                        If Not ImportarRegistroPortal(tabla, pendiente) Then
                            LogEventos.Escribir("ImportarTablasPortal: " & referencia & ". Sigue pendiente.")
                        End If
                    Catch ex As Exception
                        LogEventos.Escribir("ImportarTablasPortal: " & referencia & ". Sigue pendiente. " & ex.GetType().Name)
                    End Try
                    ultimoIdDescargaPortal(tabla) = CLng(pendiente("id"))
                Next
                If pendientes.Rows.Count < 50 Then ultimoIdDescargaPortal(tabla) = 0
            End Using
        Next
    End Sub

    Private Function ValidarTriggersDescargaPortal(ByVal tablas As String()) As Boolean
        Using triggers As DataTable = tb_Recordset_MySQL_local(
            "SELECT EVENT_OBJECT_TABLE, EVENT_MANIPULATION FROM information_schema.TRIGGERS " &
            "WHERE TRIGGER_SCHEMA = DATABASE() AND ACTION_TIMING = 'AFTER' " &
            "AND EVENT_MANIPULATION IN ('INSERT','UPDATE') AND ACTION_STATEMENT LIKE '%IS_USED_LOCK%histomedic_descarga_portal:%'")
            Return tablas.All(Function(tabla) {"INSERT", "UPDATE"}.All(
                Function(operacion) triggers.Rows.Cast(Of DataRow)().Any(
                    Function(fila) String.Equals(fila("EVENT_OBJECT_TABLE").ToString(), tabla, StringComparison.OrdinalIgnoreCase) AndAlso
                                   String.Equals(fila("EVENT_MANIPULATION").ToString(), operacion, StringComparison.OrdinalIgnoreCase))))
        End Using
    End Function

    Private Function ImportarRegistroPortal(ByVal tabla As String, ByVal fila As DataRow) As Boolean
        Dim guid As String = fila("guid_system").ToString()
        Dim idServicioLocal As Object = Nothing
        If tabla = "tb_servicios_sistemas_detalle" Then
            ' El servicio_id recibido pertenece al portal. Su GUID identifica la cabecera local.
            Dim idPadrePortal As String = Convert.ToString(fila("servicio_id"), System.Globalization.CultureInfo.InvariantCulture)
            Dim idPadre As Long
            If Not Long.TryParse(idPadrePortal, idPadre) OrElse idPadre <= 0 Then Return False
            Using servicioPortal As DataTable = tb_Recordset_MySQL_Central(
                "SELECT guid_system FROM tb_servicios_sistemas WHERE id = @id", idPadre, "@id")
                If servicioPortal Is Nothing OrElse servicioPortal.Rows.Count <> 1 Then Return False
                Dim guidPadre As String = servicioPortal.Rows(0)("guid_system").ToString()
                If String.IsNullOrWhiteSpace(guidPadre) Then Return False
                Using servicioLocal As DataTable = tb_Recordset_MySQL_local(
                    "SELECT id FROM tb_servicios_sistemas WHERE guid_system = @clave", guidPadre)
                    If servicioLocal.Rows.Count <> 1 Then Return False
                    idServicioLocal = servicioLocal.Rows(0)("id")
                End Using
            End Using
        End If

        Dim valores As New Dictionary(Of String, Object) From {{"@guid", guid}}
        Dim asignaciones As New List(Of String)()
        Dim acuse As New Dictionary(Of String, Object) From {{"@guid", guid}}
        Dim version As New List(Of String)()
        For Each columna As DataColumn In fila.Table.Columns
            Dim nombre As String = columna.ColumnName
            If String.Equals(nombre, "guid_system", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(nombre, "sinc_system", StringComparison.OrdinalIgnoreCase) Then Continue For
            Dim campo As String = "`" & nombre.Replace("`", "``") & "`"
            Dim parametro As String = "@dato" & version.Count.ToString()
            ' Confirmar solo la versión leída. Si el portal cambió la fila, el siguiente ciclo la descarga.
            version.Add(campo & " <=> " & parametro)
            acuse.Add(parametro, fila(columna))
            If String.Equals(nombre, "id", StringComparison.OrdinalIgnoreCase) OrElse
               (tabla = "tb_servicios_sistemas" AndAlso String.Equals(nombre, "sinc", StringComparison.OrdinalIgnoreCase)) Then Continue For
            asignaciones.Add(campo & " = " & parametro)
            valores.Add(parametro, If(idServicioLocal IsNot Nothing AndAlso String.Equals(nombre, "servicio_id", StringComparison.OrdinalIgnoreCase),
                                      idServicioLocal, fila(columna)))
        Next
        If asignaciones.Count = 0 Then Return False

        If Not GuardarDescargaPortalLocal(tabla, asignaciones, valores) Then Return False
        Return Update_Central("UPDATE " & tabla & " SET sinc_system = 0 WHERE guid_system = @guid AND sinc_system = 1 AND " &
                              String.Join(" AND ", version), acuse)
    End Function

    Private Function GuardarDescargaPortalLocal(ByVal tabla As String, ByVal asignaciones As List(Of String),
                                               ByVal valores As Dictionary(Of String, Object)) As Boolean
        If cx_MySQL_local.State <> ConnectionState.Open Then Return False
        Const nombreBloqueo As String = "CONCAT('histomedic_descarga_portal:', CONNECTION_ID())"
        Using cmd As New MySqlConnector.MySqlCommand("SELECT GET_LOCK(" & nombreBloqueo & ", 0)", cx_MySQL_local)
            If Not Object.Equals(Convert.ToString(cmd.ExecuteScalar()), "1") Then Return False
            Try
                cmd.Parameters.AddWithValue("@guid", valores("@guid"))
                cmd.CommandText = "SELECT COUNT(*) FROM " & tabla & " WHERE guid_system = @guid"
                Dim coincidencias As Integer = CInt(cmd.ExecuteScalar())
                If coincidencias > 1 Then Return False

                Dim campos As String = String.Join(", ", asignaciones) & ", sinc_system = 0"
                cmd.CommandText = If(coincidencias = 0,
                    "INSERT INTO " & tabla & " SET guid_system = @guid, " & campos,
                    "UPDATE " & tabla & " SET " & campos & " WHERE guid_system = @guid")
                For Each dato As KeyValuePair(Of String, Object) In valores
                    If dato.Key <> "@guid" Then cmd.Parameters.AddWithValue(dato.Key, dato.Value)
                Next
                Return cmd.ExecuteNonQuery() = 1
            Finally
                Try
                    cmd.Parameters.Clear()
                    cmd.CommandText = "SELECT RELEASE_LOCK(" & nombreBloqueo & ")"
                    If Not Object.Equals(Convert.ToString(cmd.ExecuteScalar()), "1") Then cx_MySQL_local.Close()
                Catch
                    cx_MySQL_local.Close()
                    Throw
                End Try
            End Try
        End Using
    End Function

    Private Sub ImportarFirmasRecibido()

        Dim tb_servicios_sistemas As DataTable
        tb_servicios_sistemas = tb_Recordset_MySQL_Central("SELECT " & _
                                                          "tss.* " & _
                                                          "FROM tb_servicios_sistemas tss " & _
                                                          "where tss.sinc = 1 AND tss.firmado = 1 LIMIT 5", descargaBinaria:=True)

        If tb_servicios_sistemas Is Nothing OrElse tb_servicios_sistemas.Rows.Count = 0 Then
            Exit Sub
        End If

        Try
            Me.ProgressBarX1.Minimum = 0
            Me.ProgressBarX1.Maximum = tb_servicios_sistemas.Rows.Count
            Me.ProgressBarX1.Text = Me.ProgressBarX1.Text & " avance: 0 de " & tb_servicios_sistemas.Rows.Count
        Catch ex2 As Exception
        End Try

        For i As Integer = 0 To tb_servicios_sistemas.Rows.Count - 1

            Dim servicio As DataRow = tb_servicios_sistemas.Rows(i)
            Dim IdRegistroServicio_It As String = servicio("id").ToString()
            Dim guidServicio As String = If(servicio.Table.Columns.Contains("guid_system"), servicio("guid_system").ToString(), "")
            Dim usarGuid As Boolean = Not String.IsNullOrWhiteSpace(guidServicio)
            Dim filtroServicio As String = If(usarGuid, " WHERE guid_system = @clave", " WHERE id = @clave")
            Dim claveServicio As Object = If(usarGuid, CObj(guidServicio), servicio("id"))
            Dim existeLocal As Boolean
            Using servicioLocal As DataTable = tb_Recordset_MySQL_local("SELECT id FROM tb_servicios_sistemas" & filtroServicio, claveServicio)
                existeLocal = servicioLocal.Rows.Count = 1
            End Using

            If Not existeLocal Then
                LogEventos.Escribir("No se encontró en local el servicio firmado del portal ID " & IdRegistroServicio_It &
                                    If(usarGuid, " por GUID.", " por ID.") & " Sigue pendiente.")
            Else

                Dim NombreFotoServicio As String = servicio("foto_servicio").ToString()
                Dim fotoTransferida As Boolean = String.IsNullOrWhiteSpace(NombreFotoServicio)
                Dim ArchivoTemporal As String = Nothing
                If Not fotoTransferida Then
                    Try
                        If NombreFotoServicio <> System.IO.Path.GetFileName(NombreFotoServicio) OrElse
                           NombreFotoServicio = "." OrElse NombreFotoServicio = ".." Then
                            Throw New InvalidOperationException("La referencia de la foto debe ser un nombre de archivo.")
                        End If
                        Dim nombreEnUrl As String = Uri.EscapeDataString(NombreFotoServicio)
                        Dim RutaTemporal As String = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Histomedic")
                        System.IO.Directory.CreateDirectory(RutaTemporal)
                        ArchivoTemporal = System.IO.Path.Combine(RutaTemporal, Guid.NewGuid().ToString("N") & ".tmp")

                        Dim FTP_Remoto_Ruta As String = FTP_Remoto_Host & "/portal.histomedic.mx/Assets/files/servicios/" & nombreEnUrl

                        Try
                            My.Computer.Network.DownloadFile(FTP_Remoto_Ruta, ArchivoTemporal, FTP_Remoto_Usuario, FTP_Remoto_Password)
                            'LogEventos.Escribir("Imagen descargada desde FTP remoto: " & NombreFotoServicio & " para el servicio id: " & IdRegistroServicio_It.ToString())
                        Catch ex As Exception
                            LogEventos.Escribir("Error al descargar imagen desde FTP remoto para servicio id: " & IdRegistroServicio_It.ToString() & " - " & ex.Message)
                            Continue For
                        End Try


                        '== PASO 2: Subir imagen al FTP local (127.0.0.1) en carpeta FTP_SERVICIOS == ==
                        If System.IO.File.Exists(ArchivoTemporal) AndAlso New System.IO.FileInfo(ArchivoTemporal).Length > 0 Then
                            Try
                                Dim FTP_Local_Host As String = IpServidor
                                Dim FTP_Local_Usuario As String = Me.FTP_USUARIO
                                Dim FTP_Local_Password As String = Me.FTP_PASSWORD
                                Dim FTP_Local_Ruta As String = "ftp://" & FTP_Local_Host & "/FTP_SERVICIOS/" & nombreEnUrl

                                Dim ftpRequest As System.Net.FtpWebRequest = CType(System.Net.WebRequest.Create(FTP_Local_Ruta), System.Net.FtpWebRequest)
                                ftpRequest.Method = System.Net.WebRequestMethods.Ftp.UploadFile
                                ftpRequest.Credentials = New System.Net.NetworkCredential(FTP_Local_Usuario, FTP_Local_Password)
                                ftpRequest.UseBinary = True
                                ftpRequest.UsePassive = True
                                ftpRequest.KeepAlive = False

                                Dim bytesArchivo() As Byte = System.IO.File.ReadAllBytes(ArchivoTemporal)
                                ftpRequest.ContentLength = bytesArchivo.Length

                                Using streamSalida As System.IO.Stream = ftpRequest.GetRequestStream()
                                    streamSalida.Write(bytesArchivo, 0, bytesArchivo.Length)
                                End Using

                                Using ftpResponse As System.Net.FtpWebResponse = CType(ftpRequest.GetResponse(), System.Net.FtpWebResponse)
                                    fotoTransferida = CInt(ftpResponse.StatusCode) >= 200 AndAlso CInt(ftpResponse.StatusCode) < 300
                                End Using

                            Catch ex As Exception
                                LogEventos.Escribir("Error al subir imagen al FTP local para servicio id: " & IdRegistroServicio_It.ToString() & " - " & ex.Message)
                            End Try
                        End If

                    Catch ex As Exception
                        LogEventos.Escribir("Error general al procesar imagen FTP del servicio id: " & IdRegistroServicio_It.ToString() & " - " & ex.Message)
                    Finally
                        If ArchivoTemporal IsNot Nothing Then
                            Try
                                System.IO.File.Delete(ArchivoTemporal)
                            Catch ex As Exception
                                LogEventos.Escribir("No se pudo limpiar la foto temporal del servicio del portal ID " & IdRegistroServicio_It & ".")
                            End Try
                        End If
                    End Try
                End If

                If Not fotoTransferida Then
                    LogEventos.Escribir("La foto del servicio del portal ID " & IdRegistroServicio_It & " sigue pendiente. Se conserva sinc = 1.")
                    Continue For
                End If

                Dim parametrosFirma As New Dictionary(Of String, Object) From {
                    {"@clave", claveServicio}, {"@estatus", servicio("estatus")}, {"@firmado", servicio("firmado")},
                    {"@usuario", servicio("ccveusuario_recibe")}, {"@fecha", servicio("fchregistro_recibe")},
                    {"@firma", servicio("firma_recibe")}, {"@foto", servicio("foto_servicio")}
                }
                If Not Update_local("UPDATE tb_servicios_sistemas SET estatus = @estatus, firmado = @firmado, ccveusuario_recibe = @usuario, " &
                                    "fchregistro_recibe = @fecha, firma_recibe = @firma, foto_servicio = @foto, sinc = 0" & filtroServicio, parametrosFirma) Then
                    LogEventos.Escribir("Error al sincronizar el dato en la base de datos tb_servicios_sistemas del servicio firmado con id: " & tb_servicios_sistemas.Rows(i).Item("id").ToString & "")
                Else
                    If Not Update_Central("UPDATE tb_servicios_sistemas SET sinc = 0" & filtroServicio &
                                          " AND sinc = 1 AND firmado = 1 AND foto_servicio <=> @foto AND fchregistro_recibe <=> @fecha",
                                          New Dictionary(Of String, Object) From {
                                              {"@clave", claveServicio}, {"@foto", servicio("foto_servicio")}, {"@fecha", servicio("fchregistro_recibe")}
                                          }) Then
                        LogEventos.Escribir("Error al actualizar el valor sinc = 0 de tb_servicios_sistemas en el portal con id: " & tb_servicios_sistemas.Rows(i).Item("id").ToString & "")
                    End If
                End If

            End If

            Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1
            Me.ProgressBarX1.Text = "ImportarFirmasRecibido. " & Me.ProgressBarX1.Value & " de " & Me.ProgressBarX1.Maximum

        Next

        Me.ProgressBarX1.Value = 0


    End Sub


    ''' <summary>
    ''' Importar Foto Activo Fijo
    ''' </summary>
    ''' <remarks></remarks>
    Private Sub ImportarFotoActivoFijo()

        Dim tb_foto_activo_fijo As DataTable
        tb_foto_activo_fijo = tb_Recordset_MySQL_Central("SELECT " & _
                                                          "t.Id, t.foto, t.sinc " & _
                                                          "FROM tb_almacen_existencias_series2 t " & _
                                                          "where t.sinc = 1 LIMIT 5", descargaBinaria:=True)

        If tb_foto_activo_fijo Is Nothing OrElse tb_foto_activo_fijo.Rows.Count = 0 Then
            Exit Sub
        End If

        Try
            Me.ProgressBarX1.Minimum = 0
            Me.ProgressBarX1.Maximum = tb_foto_activo_fijo.Rows.Count
            Me.ProgressBarX1.Text = Me.ProgressBarX1.Text & " avance: 0 de " & tb_foto_activo_fijo.Rows.Count
        Catch ex2 As Exception
        End Try

        For i As Integer = 0 To tb_foto_activo_fijo.Rows.Count - 1

            '== Obtenemos el id de registro DE PORTAL == ==
            Dim IdRegistroFoto_It As Integer = 0
            IdRegistroFoto_It = tb_foto_activo_fijo.Rows(i).Item("Id").ToString

            '== Verificamos si el id de foto de plataforma existe en la DB local == ==
            Dim tb_temp_foto_activo_fijo As DataTable
            tb_temp_foto_activo_fijo = tb_Recordset_MySQL_local("Select id from tb_almacen_existencias_series2 where id = '" & IdRegistroFoto_It & "'")

            Dim IdClienteLocal As Integer = 0
            If tb_temp_foto_activo_fijo.Rows.Count = 0 Then

                LogEventos.Escribir("ADVERTENCIA: EL reigstro de la foto con id: " & tb_foto_activo_fijo.Rows(i).Item("Id").ToString & " no existe en base de datos local, verifique.")

                If Not Update_Central("tb_almacen_existencias_series2", _
                                      "sinc = 0", _
                                      "Id", IdRegistroFoto_It) Then
                    LogEventos.Escribir("Error al sincronizar el dato en la base de datos tb_almacen_existencias_series2 la foto con el id: " & tb_foto_activo_fijo.Rows(i).Item("Id").ToString & "")
                End If

            Else

                '== PASO 1: Descargar imagen desde FTP remoto a carpeta temporal == ==
                Dim NombreFotoActivoFijo As String = tb_foto_activo_fijo.Rows(i).Item("foto").ToString
                If NombreFotoActivoFijo <> "" Then
                    Try
                        '-- Ruta temporal local para guardar la imagen descargada --
                        Dim RutaTemporal As String = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Histomedic")
                        If Not System.IO.Directory.Exists(RutaTemporal) Then
                            System.IO.Directory.CreateDirectory(RutaTemporal)
                        End If
                        Dim ArchivoTemporal As String = System.IO.Path.Combine(RutaTemporal, NombreFotoActivoFijo)
                        Try
                            System.IO.File.Delete(ArchivoTemporal)
                        Catch ex As Exception
                        End Try

                        Dim FTP_Remoto_Ruta As String = FTP_Remoto_Host & "/portal.histomedic.mx/Assets/files/activofijo/" & NombreFotoActivoFijo

                        Try
                            My.Computer.Network.DownloadFile(FTP_Remoto_Ruta, ArchivoTemporal, FTP_Remoto_Usuario, FTP_Remoto_Password)
                            'LogEventos.Escribir("Imagen descargada desde FTP remoto: " & NombreFotoActivoFijo & " para el tb_almacen_existencias_series2.id: " & IdRegistroFoto_It.ToString())
                        Catch ex As Exception
                            LogEventos.Escribir("Error al descargar imagen desde FTP remoto para tb_almacen_existencias_series2.id: " & IdRegistroFoto_It.ToString() & " - " & ex.Message)
                        End Try

                        '== PASO 2: Subir imagen al FTP local (127.0.0.1) en carpeta FTP_ACTIVO_FIJO == ==
                        If System.IO.File.Exists(ArchivoTemporal) Then
                            Try
                                Dim FTP_Local_Host As String = IpServidor
                                Dim FTP_Local_Usuario As String = Me.FTP_USUARIO
                                Dim FTP_Local_Password As String = Me.FTP_PASSWORD
                                Dim FTP_Local_Ruta As String = "ftp://" & FTP_Local_Host & "/FTP_ACTIVO_FIJO/" & NombreFotoActivoFijo

                                Dim ftpRequest As System.Net.FtpWebRequest = CType(System.Net.WebRequest.Create(FTP_Local_Ruta), System.Net.FtpWebRequest)
                                ftpRequest.Method = System.Net.WebRequestMethods.Ftp.UploadFile
                                ftpRequest.Credentials = New System.Net.NetworkCredential(FTP_Local_Usuario, FTP_Local_Password)
                                ftpRequest.UseBinary = True
                                ftpRequest.UsePassive = True
                                ftpRequest.KeepAlive = False

                                Dim bytesArchivo() As Byte = System.IO.File.ReadAllBytes(ArchivoTemporal)
                                ftpRequest.ContentLength = bytesArchivo.Length

                                Using streamSalida As System.IO.Stream = ftpRequest.GetRequestStream()
                                    streamSalida.Write(bytesArchivo, 0, bytesArchivo.Length)
                                End Using

                                Using ftpResponse As System.Net.FtpWebResponse = CType(ftpRequest.GetResponse(), System.Net.FtpWebResponse)
                                    'LogEventos.Escribir("Imagen subida a FTP local (FTP_ACTIVO_FIJO): " & NombreFotoActivoFijo & " - Estado: " & ftpResponse.StatusDescription.Trim())
                                End Using

                            Catch ex As Exception
                                LogEventos.Escribir("Error al subir imagen al FTP local para tb_almacen_existencias_series2.id: " & IdRegistroFoto_It.ToString() & " - " & ex.Message)
                            End Try
                        End If

                    Catch ex As Exception
                        LogEventos.Escribir("Error general al procesar imagen FTP del tb_almacen_existencias_series2.id: " & IdRegistroFoto_It.ToString() & " - " & ex.Message)
                    End Try
                End If

                If Not Update_local("tb_almacen_existencias_series2", _
                                     "foto = '" & tb_foto_activo_fijo.Rows(i).Item("foto").ToString & "', " & _
                                     "sinc = 0", _
                                     "id", IdRegistroFoto_It) Then
                    LogEventos.Escribir("Error al sincronizar el dato en la base de datos tb_almacen_existencias_series2 del id: " & tb_foto_activo_fijo.Rows(i).Item("Id").ToString & "")

                Else
                    If Not Update_Central("tb_almacen_existencias_series2", _
                                    "sinc = 0", _
                                    "id", IdRegistroFoto_It) Then
                        LogEventos.Escribir("Error al actualizar el valor sinc = 0 de tb_almacen_existencias_series2 en el portal con id: " & tb_foto_activo_fijo.Rows(i).Item("Id").ToString & "")
                    End If
                End If

            End If

            Me.ProgressBarX1.Value = Me.ProgressBarX1.Value + 1
            Me.ProgressBarX1.Text = "ImportarFotoActivoFijo. " & Me.ProgressBarX1.Value & " de " & Me.ProgressBarX1.Maximum

        Next

        Me.ProgressBarX1.Value = 0


    End Sub


#End Region

  
End Class

Public Class LogEventos

    Private Shared ReadOnly RutaLog As String =
        Path.Combine(Application.StartupPath, "Eventos.log")

    Private Const LimiteMB As Long = 100

    Public Shared Sub Escribir(Mensaje As String)

        Try

            ' Verificar tamaño del log
            If File.Exists(RutaLog) Then

                Dim info As New FileInfo(RutaLog)
                Dim tamanoBytes As Long = info.Length

                If tamanoBytes >= (1 * 1024 * 1024) Then
                    '$"Eventos_{DateTime.Now:yyyyMMdd_HHmmss}.log")
                    Dim respaldo As String =
                        Path.Combine(
                            Application.StartupPath,
                            String.Format(
                                    "Eventos_{0:yyyyMMdd_HHmmss}.log",
                                    DateTime.Now))

                    File.Move(RutaLog, respaldo)

                    'File.Delete(RutaLog)

                End If

            End If

            Dim linea As String = String.Format(
                                    "{0:yyyy-MM-dd HH:mm:ss} - {1}",
                                    DateTime.Now,
                                    Mensaje)

            File.AppendAllText(RutaLog, linea & Environment.NewLine)

        Catch ex As Exception
            ' Ignorar errores del log
        End Try

    End Sub

End Class
