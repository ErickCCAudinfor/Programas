using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Markup;
using SigeGestor.App.ViewModels;
using SigeGestor.App.Servicios;
using SigeGestor.App.Views;
using SigeGestor.App.Views.Dialogos;
using SigeGestor.Core;
using SigeGestor.Core.Configuracion;
using SigeGestor.Core.Modelos;
using SigeGestor.Core.Registro;
using SigeGestor.Core.Servicios;

namespace SigeGestor.App;

public partial class App : Application
{
    /// <summary>
    /// Días de log que se CONSERVAN. Eran 3; se suben a 90 el 26/11/2026 porque con tres
    /// días no hay manera de saber qué uso real tiene la aplicación —a los dos días la
    /// evidencia ya no está—, y hacía falta para enseñarlo. Ocupan poquísimo.
    ///
    /// Lo que MIRAN las pantallas es otra cosa y sigue siendo corto (DiasVentanaLog): el
    /// Inicio enseña lo reciente, no el histórico, y las series de los sparkline son tramos
    /// de 3 h sobre las últimas 24 h.
    /// </summary>
    private const int DiasRetencionLog = 90;

    /// <summary>Días que miran el Inicio y «Lo que más usas».</summary>
    private const int DiasVentanaLog = 7;

    private RepositorioEntornos _entornos = null!;
    private ServicioAutenticacion _autenticacion = null!;
    private RegistroEjecuciones _registro = null!;
    private IRepositorioEjecuciones _ejecuciones = null!;

    // ============================================================
    // QUIÉN ESTÁ DENTRO
    //
    // Se apunta en Config\Usuarios.json, que al vivir el .exe en el .13 es el mismo fichero
    // para las ocho personas. Sirve para saber a quién avisar antes de actualizar la
    // aplicación: la copia va con robocopy sobre el .exe y, si alguien lo tiene abierto, el
    // fichero está bloqueado y la publicación falla.
    //
    // El latido es lo que distingue «está dentro» de «se quedó marcado». Ver EstadoUsuario.
    // ============================================================

    private readonly RepositorioEstadoUsuario _estadoUsuario = new();
    private DispatcherTimer? _latido;
    private string _loginEnCurso = "";

    /// <summary>
    /// El diario: lo que se rompe por dentro, sobre todo FUERA de una operación.
    ///
    /// Es otra cosa que RegistroEjecuciones. Aquel apunta el trabajo —qué operación, de
    /// quién, cuántas filas— y se ve en la pantalla de Ejecuciones. Este apunta los fallos
    /// del arranque, del login, de la configuración o de la interfaz, que hasta ahora no
    /// dejaban rastro: la aplicación se cerraba de golpe y no había dónde mirar.
    /// </summary>
    private readonly RegistroDiagnostico _diario = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // LO PRIMERO, antes que nada: si algo revienta montando la aplicación, que quede
        // escrito. Hasta ahora un fallo aquí cerraba el proceso sin decir ni una palabra.
        EngancharElDiario();

        FijarCulturaEspanola();

        // El cierre se controla a mano de principio a fin. No se puede usar
        // OnMainWindowClose porque al cerrar la ventana principal queremos volver al
        // login, no salir: WPF apagaría la aplicación antes de poder reabrirlo.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _entornos = new RepositorioEntornos();
        _autenticacion = new ServicioAutenticacion(_entornos);

        // El histórico son ficheros de log junto al ejecutable. Como el .exe vive en el
        // servidor .13 y todo el equipo lo abre desde ahí, el log queda compartido sin
        // más: es el mismo mecanismo del Usuarios.json de ActualizaPrecios.
        _registro = new RegistroEjecuciones
        {
            DiasRetencion = DiasRetencionLog,
            DiasVentana = DiasVentanaLog
        };
        _ejecuciones = new RepositorioEjecucionesLog(_registro);

        // Se barre lo que ya está fuera de la ventana. Es síncrono pero solo lista y borra
        // unos pocos ficheros pequeños.
        _registro.Purgar();
        _diario.Purgar();

        _diario.Info($"Arranca SigeGestor {NovedadesApp.VersionActual} en {Environment.MachineName} " +
                     $"({Environment.UserName})");

        PedirAcceso();
    }

    // ============================================================
    // EL DIARIO
    // ============================================================

    /// <summary>
    /// Los tres sitios por los que se escapa una excepción, para que no se pierda ninguna:
    ///
    ///  · DispatcherUnhandledException — lo que pasa en la interfaz, que es casi todo.
    ///  · AppDomain.UnhandledException — hilos de fondo. Aquí ya no se puede evitar que el
    ///    proceso muera; lo único que se puede hacer es dejarlo escrito antes.
    ///  · UnobservedTaskException     — tareas cuyo fallo nadie llegó a mirar. Pasan
    ///    inadvertidas por completo y suelen ser la pista de un await que falta.
    /// </summary>
    private void EngancharElDiario()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            _diario.Fallo("Error no controlado en la interfaz", args.Exception);

            // Se da por tratado y la aplicación sigue viva. Antes se cerraba de golpe y el
            // BPO perdía lo que estuviera haciendo; es preferible avisar y continuar.
            args.Handled = true;

            try
            {
                PreguntaWindow.Avisar(
                    MainWindow,
                    "Algo ha fallado",
                    "La operación que estabas haciendo no ha podido terminar, pero la " +
                    "aplicación sigue abierta. Queda apuntado en el diario, en la " +
                    $"carpeta Logs.\n\n{args.Exception.Message}",
                    TonoDialogo.Cuidado);
            }
            catch
            {
                // Si ni el aviso se puede enseñar, al menos el fallo ya está escrito.
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _diario.Fallo("Error no controlado fuera de la interfaz (la aplicación va a cerrarse)",
                          args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _diario.Fallo("Fallo en una tarea que nadie llegó a mirar", args.Exception);
            args.SetObserved();
        };
    }

    /// <summary>
    /// WPF formatea las fechas y los números de los enlaces en en-US por defecto, sin hacer
    /// caso a la cultura del hilo: la propiedad Language de FrameworkElement viene fijada a
    /// "en-US". Hay que cambiar las dos cosas o «1,86» se vería como «1.86».
    /// </summary>
    private static void FijarCulturaEspanola()
    {
        var cultura = new CultureInfo("es-ES");

        CultureInfo.DefaultThreadCurrentCulture = cultura;
        CultureInfo.DefaultThreadCurrentUICulture = cultura;
        CultureInfo.CurrentCulture = cultura;
        CultureInfo.CurrentUICulture = cultura;

        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(cultura.IetfLanguageTag)));
    }

    /// <summary>
    /// Muestra el login y, si se concede el acceso, abre la ventana principal. Al cerrarse
    /// esta se vuelve aquí, de forma que cambiar de usuario no obliga a relanzar el .exe.
    /// La aplicación solo termina cuando se cancela el login.
    /// </summary>
    private void PedirAcceso()
    {
        // ANTES de pintar el login, no después.
        //
        // Aquí todavía no se sabe quién va a entrar, así que se usa el tema del último que
        // entró desde esta máquina. Preguntando por el usuario se llega tarde: los estilos
        // resuelven sus colores al cargarse, y el login salía blanco encima de una
        // aplicación oscura hasta que se cerraba sesión una vez.
        Tema.Aplicar(_estadoUsuario.TemaDeEstaMaquina() == TemaOscuro);

        var login = new LoginWindow(new LoginViewModel(_autenticacion));

        if (login.ShowDialog() != true || login.UsuarioAutenticado is null)
        {
            Shutdown();
            return;
        }

        var usuario = login.UsuarioAutenticado;

        AbrirSesion(usuario.Login, usuario.Nombre);

        // Y ahora el suyo, que puede no ser el del compañero que usó el puesto antes.
        Tema.Aplicar(_estadoUsuario.Obtener(usuario.Login).Tema == TemaOscuro);

        AbrirPrincipal(usuario);
    }

    /// <summary>Nombre del tema oscuro tal y como se guarda en Usuarios.json.</summary>
    private const string TemaOscuro = "oscuro";

    /// <summary>
    /// Abre la ventana principal. Al cerrarla se vuelve al login, salvo que se esté
    /// rehaciendo por un cambio de tema.
    /// </summary>
    private void AbrirPrincipal(Usuario usuario)
    {
        var principal = new ShellWindow(
            usuario, _entornos, _ejecuciones, _registro, DiasVentanaLog);
        MainWindow = principal;

        // Se encola en el Dispatcher en vez de llamar directamente: así la ventana que se
        // está cerrando termina de destruirse antes de abrir el login, y la llamada no se
        // apila sobre la anterior.
        principal.Closed += (_, _) =>
        {
            if (_rehaciendoPorTema)
            {
                _rehaciendoPorTema = false;
                Dispatcher.BeginInvoke(new Action(() => AbrirPrincipal(usuario)));
                return;
            }

            CerrarSesion();
            Dispatcher.BeginInvoke(new Action(PedirAcceso));
        };

        principal.Show();
    }

    private bool _rehaciendoPorTema;

    /// <summary>
    /// Cambia de tema y REHACE la ventana principal.
    ///
    /// Rehacerla no es pereza: está medido. Al cambiar los diccionarios con una ventana ya
    /// pintada, su fondo se quedaba igual —#FFFBFBFC antes y después—, porque los
    /// StaticResource ya estaban resueltos. O se vuelve a crear, o el cambio solo se vería
    /// en las pantallas que se abrieran a partir de ese momento, que es peor: media
    /// aplicación de cada color.
    ///
    /// No se pasa por el login: la sesión sigue abierta y el latido no se toca. Lo que había
    /// en marcha tampoco se pierde, porque las ejecuciones viven en el repositorio, no en la
    /// ventana.
    /// </summary>
    public void CambiarTema(Usuario usuario, bool oscuro)
    {
        var estado = _estadoUsuario.Obtener(usuario.Login);
        estado.Tema = oscuro ? TemaOscuro : "";
        _estadoUsuario.Guardar(estado);

        Tema.Aplicar(oscuro);

        _rehaciendoPorTema = true;
        MainWindow?.Close();
    }

    /// <summary>
    /// Apunta la entrada y arranca el latido. Se vuelve a pasar por aquí al cambiar de
    /// usuario sin cerrar el .exe, así que primero se cierra lo que hubiera abierto.
    /// </summary>
    private void AbrirSesion(string login, string nombre)
    {
        CerrarSesion();

        _loginEnCurso = login;
        _estadoUsuario.MarcarEntrada(login, nombre);

        // A partir de aqui, cada linea del diario lleva delante quien la provoco. Es lo
        // que permite leer un diario compartido por ocho personas y saber de quien es
        // cada cosa.
        _diario.Login = login;
        _diario.Info($"Entra {nombre}");

        _latido = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(RepositorioEstadoUsuario.MinutosEntreLatidos)
        };
        _latido.Tick += (_, _) => _estadoUsuario.Latido(_loginEnCurso);
        _latido.Start();
    }

    private void CerrarSesion()
    {
        _latido?.Stop();
        _latido = null;

        if (_loginEnCurso.Length == 0) return;

        _estadoUsuario.MarcarSalida(_loginEnCurso);
        _diario.Info("Sale");
        _diario.Login = "";
        _loginEnCurso = "";
    }

    /// <summary>
    /// Por si se sale por una vía que no pasa por cerrar la ventana —cancelar el login con el
    /// shell ya cerrado, o un Shutdown—. Lo que NO se puede cubrir es matar el proceso o
    /// apagar la máquina: para eso está el latido.
    /// </summary>
    protected override void OnExit(ExitEventArgs e)
    {
        CerrarSesion();
        base.OnExit(e);
    }
}
