Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions

Namespace Registro

    ''' <summary>Gravedad de una anotación del diario.</summary>
    Public Enum Gravedad
        Info
        Aviso
        Error_
    End Enum

    ''' <summary>
    ''' El diario de la aplicación: lo que pasa por dentro, no lo que hace el usuario.
    '''
    ''' QUÉ LO DIFERENCIA DE RegistroEjecuciones. Aquel apunta el TRABAJO —qué operación, de
    ''' quién, cuántas filas— y es el que alimenta la pantalla de Ejecuciones. Este apunta lo
    ''' que se rompe, y sobre todo lo que se rompe FUERA de una operación: el arranque, el
    ''' login, leer la configuración, cambiar de sección, un fallo de interfaz. Hasta ahora
    ''' nada de eso dejaba rastro: la aplicación se cerraba de golpe y no había dónde mirar.
    '''
    ''' MISMO MECANISMO QUE EL OTRO LOG, que está probado con las ocho personas: un fichero
    ''' por máquina y día junto al ejecutable, apéndice puro. Ocho procesos de equipos
    ''' distintos escribiendo en el mismo fichero por SMB es donde las líneas se entrelazan;
    ''' escribiendo cada uno el suyo no hay bloqueos que gestionar.
    '''
    ''' TEXTO PLANO, no JSON. El otro log lo lee la aplicación para pintar una pantalla; este
    ''' lo lee una persona a las ocho de la mañana cuando alguien dice «se me ha cerrado».
    ''' Una línea por anotación, con la hora delante, para poder abrirlo con el Bloc de notas
    ''' y buscar con Ctrl+F.
    '''
    ''' NUNCA LANZA. Un diario que tumba la aplicación que intenta diagnosticar no vale nada.
    ''' </summary>
    Public Class RegistroDiagnostico

        Public Const NombreCarpeta As String = "Logs"
        Private Const Prefijo As String = "diario-"
        Private Const Extension As String = ".log"

        ''' <summary>Días que se conservan. Los mismos que el log de ejecuciones.</summary>
        Public Property DiasRetencion As Integer = 90

        Private ReadOnly _equipo As String = SanearParaNombre(Environment.MachineName)
        Private ReadOnly _candado As New Object()

        ''' <summary>Quién está dentro. Se rellena al entrar; vacío mientras no hay sesión.</summary>
        Public Property Login As String = ""

        Public ReadOnly Property Carpeta As String
            Get
                Return Path.Combine(AppContext.BaseDirectory, NombreCarpeta)
            End Get
        End Property

        Private Function RutaDe(dia As Date) As String
            Return Path.Combine(Carpeta, $"{Prefijo}{dia:yyyyMMdd}-{_equipo}{Extension}")
        End Function

        ' ============================================================
        ' ESCRITURA
        ' ============================================================

        Public Sub Info(mensaje As String)
            Escribir(Gravedad.Info, mensaje, Nothing)
        End Sub

        Public Sub Aviso(mensaje As String)
            Escribir(Gravedad.Aviso, mensaje, Nothing)
        End Sub

        Public Sub Fallo(mensaje As String, Optional ex As Exception = Nothing)
            Escribir(Gravedad.Error_, mensaje, ex)
        End Sub

        ''' <summary>
        ''' Una línea por anotación; si hay excepción, su detalle debajo indentado.
        '''
        ''' Síncrono y con candado a propósito: esto se llama desde el manejador de
        ''' excepciones no controladas, justo cuando la aplicación puede estar a punto de
        ''' morir. Un Await ahí no llega a completarse y la anotación se pierde, que es
        ''' precisamente la que hacía falta.
        ''' </summary>
        Private Sub Escribir(nivel As Gravedad, mensaje As String, ex As Exception)

            Try
                Dim sb As New StringBuilder()

                Dim etiqueta As String
                Select Case nivel
                    Case Gravedad.Aviso : etiqueta = "AVISO"
                    Case Gravedad.Error_ : etiqueta = "ERROR"
                    Case Else : etiqueta = "INFO "
                End Select

                sb.Append($"{Date.Now:yyyy-MM-dd HH:mm:ss} {etiqueta} ")
                If Login.Length > 0 Then sb.Append($"[{Login}] ")
                sb.AppendLine(SinSecretos(mensaje))

                If ex IsNot Nothing Then
                    sb.AppendLine($"    {ex.GetType().Name}: {SinSecretos(ex.Message)}")

                    Dim interna = ex.InnerException
                    Dim hondo = 0
                    While interna IsNot Nothing AndAlso hondo < 3
                        sb.AppendLine($"    -> {interna.GetType().Name}: {SinSecretos(interna.Message)}")
                        interna = interna.InnerException
                        hondo += 1
                    End While

                    If Not String.IsNullOrWhiteSpace(ex.StackTrace) Then
                        For Each linea In ex.StackTrace.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries).Take(12)
                            sb.AppendLine("      " & linea.Trim())
                        Next
                    End If
                End If

                SyncLock _candado
                    Directory.CreateDirectory(Carpeta)
                    File.AppendAllText(RutaDe(Date.Today), sb.ToString(), Encoding.UTF8)
                End SyncLock

            Catch
                ' Un diario que revienta no sirve de nada. Se traga y sigue.
            End Try

        End Sub

        ''' <summary>
        ''' Tapa lo que no puede acabar en un fichero compartido por ocho personas.
        '''
        ''' Las cadenas de conexión llevan usuario y contraseña, y aparecen en los mensajes de
        ''' más de una excepción de SQL. El log vive en el .13, que lo lee todo el equipo.
        ''' </summary>
        Friend Shared Function SinSecretos(texto As String) As String

            If String.IsNullOrEmpty(texto) Then Return ""

            Dim limpio = Regex.Replace(texto,
                                       "(Password|Pwd)\s*=\s*[^;""']*",
                                       "$1=***",
                                       RegexOptions.IgnoreCase)

            limpio = Regex.Replace(limpio,
                                   "(User\s*ID|Uid)\s*=\s*[^;""']*",
                                   "$1=***",
                                   RegexOptions.IgnoreCase)

            Return limpio

        End Function

        ' ============================================================
        ' LIMPIEZA
        ' ============================================================

        ''' <summary>Borra los diarios anteriores a la ventana. Devuelve cuántos.</summary>
        Public Function Purgar() As Integer

            If Not Directory.Exists(Carpeta) Then Return 0

            Dim limite = Date.Today.AddDays(-Math.Max(1, DiasRetencion))
            Dim borrados = 0

            For Each ruta In Directory.EnumerateFiles(Carpeta, Prefijo & "*" & Extension).ToList()
                Dim fecha = FechaDe(ruta)
                If fecha = Date.MinValue OrElse fecha >= limite Then Continue For
                Try
                    File.Delete(ruta)
                    borrados += 1
                Catch ex As IOException
                Catch ex As UnauthorizedAccessException
                End Try
            Next

            Return borrados

        End Function

        ''' <summary>La fecha del nombre del fichero, o MinValue si no se reconoce.</summary>
        Private Shared Function FechaDe(ruta As String) As Date

            Dim nombre = Path.GetFileNameWithoutExtension(ruta)
            Dim guion = nombre.IndexOf("-"c)
            If guion < 0 OrElse nombre.Length < guion + 9 Then Return Date.MinValue

            Dim trozo = nombre.Substring(guion + 1, 8)
            Dim fecha As Date
            If Date.TryParseExact(trozo, "yyyyMMdd", CultureInfo.InvariantCulture,
                                  DateTimeStyles.None, fecha) Then
                Return fecha
            End If

            Return Date.MinValue

        End Function

        Private Shared Function SanearParaNombre(texto As String) As String
            Dim invalidos = Path.GetInvalidFileNameChars()
            Dim sb As New StringBuilder(texto.Length)
            For Each c In texto
                sb.Append(If(Array.IndexOf(invalidos, c) >= 0 OrElse c = "-"c, "_"c, c))
            Next
            Return sb.ToString()
        End Function

    End Class

End Namespace
