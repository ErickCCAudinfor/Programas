using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using SigeGestor.App.Servicios;
using SigeGestor.App.ViewModels;
using SigeGestor.App.Views.Paginas;
using SigeGestor.Core.Configuracion;
using SigeGestor.Core.Modelos;
using SigeGestor.Core.Operaciones;
using SigeGestor.Core.Registro;
using SigeGestor.Core.Servicios;
using SigeGestor.Core.Sesion;
using System.Windows.Media;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SigeGestor.App.Views;

/// <summary>
/// Ventana principal: barra lateral con las secciones, barra superior con la línea de entorno
/// y el área donde vive la página de la sección activa.
///
/// Las páginas se crean la primera vez que se entra en su sección y se guardan: así volver a
/// una sección conserva lo que hubiera escrito, y no se paga el coste de montarlas todas al
/// arrancar.
/// </summary>
public partial class ShellWindow : Window
{
    private readonly ShellViewModel _vm;
    private readonly Dictionary<Seccion, UserControl> _paginas = new();
    private readonly Usuario _usuario;
    private readonly RepositorioEntornos _entornos;
    private readonly RegistroEjecuciones _registro;
    private readonly IRepositorioEjecuciones _ejecuciones;
    private readonly int _diasVentanaLog;
    private readonly BuscadorViewModel _buscador = new();

    /// <summary>
    /// Lo que hay corriendo, para poder decirlo en la cabecera y volver a verlo.
    ///
    /// Y para MANTENER VIVA la pagina: cambiar de pantalla es «AreaContenido.Content = otra», y
    /// los formularios de operacion no se guardan en cache a proposito. Sin esta lista, al
    /// salir de una ejecucion no quedaba nada que la referenciase: la tarea seguia corriendo
    /// pero no habia forma de volver a ella.
    /// </summary>
    private readonly EjecucionesEnCurso _enCurso = new();

    public ShellWindow(Usuario usuario,
                       RepositorioEntornos entornos,
                       IRepositorioEjecuciones ejecuciones,
                       RegistroEjecuciones registro,
                       int diasVentanaLog)
    {
        InitializeComponent();

        _usuario = usuario;
        _entornos = entornos;
        _registro = registro;
        _ejecuciones = ejecuciones;
        _diasVentanaLog = diasVentanaLog;

        PintarBotonTema();

        // Se arranca en Replica: es el entorno de lectura, el que no bloquea a los usuarios
        // de SIGE. Cada operación elige el suyo cuando se abre; esto es solo el de la barra.
        EntornoBD? entorno = null;
        try
        {
            entorno = entornos.Obtener(ClaveEntorno.Replica);
        }
        catch (ConfiguracionNoDisponibleException)
        {
            // Sin Replica configurada se sigue adelante y la barra queda en neutro, en vez
            // de impedir el acceso a alguien que solo quiere consultar otra cosa.
        }

        SesionActual.EntornoActivo = entorno;

        _vm = new ShellViewModel(usuario, entorno);
        _vm.PropertyChanged += VmPropertyChanged;
        DataContext = _vm;

        // La paleta de busqueda tiene su PROPIO ViewModel, y se le asigna aqui y no al abrirla.
        // Asignandolo en AbrirBuscador, hasta la primera vez que se pulsaba Ctrl+K la capa
        // heredaba el DataContext de la ventana —el ShellViewModel— y todos sus enlaces
        // fallaban al cargar: «'Seleccionado' property not found on 'ShellViewModel'»,
        // VisibilidadAyuda, VisibilidadSinResultados... Estar Collapsed no evita que WPF
        // evalue los enlaces, solo que mida y pinte.
        CapaBuscador.DataContext = _buscador;

        IndicadorEnCurso.DataContext = _enCurso;
        _enCurso.VolverPedido += (_, tarea) => VolverA(tarea);

        MostrarSeccion(_vm.SeccionActual);

        // Ctrl+K a nivel de ventana. Con PreviewKeyDown y no KeyDown para que funcione aunque
        // el foco esté dentro de un cuadro de texto de una operación, que es lo normal.
        PreviewKeyDown += ShellPreviewKeyDown;
    }

    /// <summary>
    /// La campana lleva a Novedades. Antes era un botón sin Click: se pulsaba y no pasaba nada.
    /// Al llegar allí se marcan como leídas y el punto se apaga solo.
    /// </summary>
    private void Campana_Click(object sender, RoutedEventArgs e) => _vm.Ir(Seccion.Novedades);

    /// <summary>
    /// El icono es el DESTINO, no el estado: en claro se ve la luna, en oscuro el sol. Y el
    /// tooltip lo dice con palabras, que un icono solo se interpreta al revés la mitad de
    /// las veces.
    /// </summary>
    private void PintarBotonTema()
    {
        var aOscuro = !Tema.EsOscuro;

        IconoTema.Data = (Geometry)Application.Current.Resources[
            aOscuro ? "IcoTemaOscuro" : "IcoTemaClaro"];

        BotonTema.ToolTip = aOscuro ? "Ponerlo oscuro" : "Ponerlo claro";
    }

    private void Tema_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).CambiarTema(_usuario, !Tema.EsOscuro);

    // ============================================================
    // LOS BOTONES DE LA VENTANA
    //
    // Sustituyen a los de Windows, que se quitaron con WindowChrome. Lo demás —arrastrar,
    // el doble clic en la cabecera, Aero Snap, los bordes— lo sigue haciendo el sistema.
    // ============================================================

    private void Minimizar_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximizar_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void Cerrar_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// El botón del medio enseña a dónde va: estando maximizada, el de restaurar.
    ///
    /// Y el relleno: WindowChrome, al maximizar, deja la ventana del tamaño de la pantalla
    /// ENTERA, y los bordes y la cabecera se salen por debajo de los bordes del monitor. Los
    /// 7 píxeles son el grosor que mete Windows ahí.
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (_estadoAnterior == WindowState.Minimized && WindowState != WindowState.Minimized)
        {
            RepintarEntera();
        }
        _estadoAnterior = WindowState;

        var maximizada = WindowState == WindowState.Maximized;

        BotonMaximizar.Tag = (Geometry)Application.Current.Resources[
            maximizada ? "IcoRestaurar" : "IcoMaximizar"];

        BotonMaximizar.ToolTip = maximizada ? "Restaurar" : "Maximizar";

        Raiz.Margin = maximizada ? new Thickness(7) : new Thickness(0);
    }

    private WindowState _estadoAnterior = WindowState.Normal;

    /// <summary>
    /// Fuerza a Windows a repintar la ventana ENTERA al volver de minimizada.
    ///
    /// POR QUÉ HACE FALTA. Al quitar el marco nativo con WindowChrome, el repintado del
    /// restaurado deja de gestionarlo el sistema. En local no se nota; por escritorio
    /// remoto, que transmite por bloques y solo lo que ha cambiado, la ventana aparece un
    /// instante a franjas con restos de lo que había antes debajo.
    ///
    /// SWP_FRAMECHANGED le dice a Windows que recalcule el marco y mande un repintado
    /// completo, en lugar de confiar en las zonas que él cree sucias. Sin mover, sin
    /// redimensionar, sin cambiar el orden y sin robar el foco: solo repintar.
    ///
    /// Va encolado porque en el momento del cambio de estado la ventana todavía no ha
    /// acabado de restaurarse y el repintado se perdería.
    /// </summary>
    private void RepintarEntera()
    {
        var ventana = new WindowInteropHelper(this).Handle;
        if (ventana == IntPtr.Zero) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            SetWindowPos(ventana, IntPtr.Zero, 0, 0, 0, 0,
                         SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            Raiz.InvalidateVisual();
        }), DispatcherPriority.Loaded);
    }

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
                                            int x, int y, int cx, int cy, uint flags);

    private void VmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SeccionActual))
        {
            MostrarSeccion(_vm.SeccionActual);
        }
    }

    private void MostrarSeccion(ItemNavegacion? item)
    {
        if (item is null) return;

        if (!_paginas.TryGetValue(item.Seccion, out var pagina))
        {
            pagina = CrearPagina(item);
            if (pagina is null) return;   // sección sin página: se ve el marcador del XAML
            _paginas[item.Seccion] = pagina;
        }

        AreaContenido.Content = pagina;
    }

    private UserControl? CrearPagina(ItemNavegacion item)
    {
        if (item.Seccion == Seccion.Inicio)
        {
            var inicio = new InicioPage(
                new InicioViewModel(_ejecuciones, _usuario) { DiasVentana = _diasVentanaLog });

            // Los dos botones de la cabecera de Inicio estaban puestos y no hacían nada.
            inicio.VerEjecucionesPedido += (_, _) => _vm.Ir(Seccion.Ejecuciones);
            inicio.NuevaEjecucionPedida += (_, _) => AbrirBuscador();

            return inicio;
        }

        if (item.Seccion == Seccion.Ejecuciones)
        {
            return new EjecucionesPage(new EjecucionesViewModel(_ejecuciones, _usuario, _enCurso));
        }

        if (item.Seccion == Seccion.Novedades)
        {
            var novedades = new NovedadesViewModel(_usuario);

            // Al marcarlas leídas se apaga el número de la barra lateral sin reiniciar.
            novedades.Leido += (_, _) => _vm.RefrescarAvisos();

            return new NovedadesPage(novedades);
        }

        if (item.Seccion == Seccion.Sugerencias)
        {
            return new SugerenciasPage(new SugerenciasViewModel(_usuario));
        }

        if (item.SeccionCatalogo is SeccionOperacion seccion)
        {
            var pagina = new SeccionPage(new SeccionViewModel(
                seccion,
                item.Titulo,
                DescripcionDe(seccion),
                item.ClaveIcono));

            pagina.OperacionElegida += (_, definicion) => AbrirOperacion(definicion, pagina);
            return pagina;
        }

        return null;
    }

    /// <summary>
    /// Abre el formulario de una operación por encima de su sección. No se guarda en caché:
    /// entrar de nuevo en una operación debe dar un formulario limpio, no lo que se dejó a
    /// medias la vez anterior.
    /// </summary>
    private void AbrirOperacion(DefinicionOperacion definicion, UserControl paginaSeccion)
    {
        // Lo que no cabe en el formulario generado tiene página propia. Son las dos rejillas de
        // mantenimiento de Ajustes; el resto de las 45 operaciones va por el camino de arriba.
        if (definicion.PaginaPropia.Length > 0)
        {
            var propia = CrearPaginaPropia(definicion, paginaSeccion);
            if (propia is not null)
            {
                AreaContenido.Content = propia;
                return;
            }
        }

        var pagina = new OperacionPage(
            new OperacionViewModel(definicion, _entornos), _registro, _usuario);

        pagina.VolverPedido += (_, _) =>
        {
            // Se sale del formulario del todo: si quedaba algo suyo en el indicador, fuera.
            _enCurso.QuitarDe(pagina);
            AreaContenido.Content = paginaSeccion;
        };

        pagina.EjecucionLanzada += (_, tarea) => _enCurso.Anadir(tarea);
        pagina.EjecucionVista += (emisor, _) => _enCurso.QuitarDe(emisor!);

        AreaContenido.Content = pagina;
    }

    /// <summary>
    /// Vuelve a la pagina de una ejecucion. Si sigue corriendo se queda en el indicador —hay
    /// que poder salir otra vez y volver—; si ya termino, se quita: ya se ha visto.
    /// </summary>
    private void VolverA(TareaEnCurso tarea)
    {
        AreaContenido.Content = tarea.Pagina;
        if (tarea.Terminada) _enCurso.Quitar(tarea);
    }

    private void EnCurso_Click(object sender, RoutedEventArgs e)
    {
        var tarea = _enCurso.Tareas.LastOrDefault();
        if (tarea is not null) VolverA(tarea);
    }

    /// <summary>
    /// Lo que hace que los cambios de las páginas propias salgan en Ejecuciones.
    ///
    /// Las operaciones normales se registran solas al pasar por EjecucionViewModel; estas tres
    /// no pasan por ahí, así que hasta ahora lo que hacían no dejaba ningún rastro. Y son las
    /// que escriben en Producción o cambian configuración que usa todo el equipo.
    /// </summary>
    private AnotadorDeCambios Anotador => new(_registro, _usuario);

    /// <summary>
    /// Las páginas propias tampoco se guardan en caché: entrar de nuevo debe releer el fichero
    /// y la base, no mostrar lo que hubiera cargado la vez anterior.
    /// </summary>
    private UserControl? CrearPaginaPropia(DefinicionOperacion definicion, UserControl paginaSeccion)
    {
        switch (definicion.PaginaPropia)
        {
            case PaginasPropias.Empresas:
                {
                    var pagina = new EmpresasPage(new EmpresasViewModel(Anotador));
                    pagina.VolverPedido += (_, _) => AreaContenido.Content = paginaSeccion;
                    return pagina;
                }

            case PaginasPropias.ModelosImpresion:
                {
                    var pagina = new ModelosImpresionPage(new ModelosImpresionViewModel(Anotador));
                    pagina.VolverPedido += (_, _) => AreaContenido.Content = paginaSeccion;
                    return pagina;
                }

            case PaginasPropias.AsignarEquipo:
                {
                    var pagina = new AsignarEquipoPage(new AsignarEquipoViewModel(_entornos, Anotador));
                    pagina.VolverPedido += (_, _) => AreaContenido.Content = paginaSeccion;
                    return pagina;
                }

            default:
                return null;
        }
    }

    private static string DescripcionDe(SeccionOperacion seccion) => seccion switch
    {
        SeccionOperacion.Precios =>
            "Todo lo que toca precios de tarifa. Estas operaciones escriben en la base de datos, " +
            "así que se ejecutan contra Producción y Replica no se ofrece como destino.",
        SeccionOperacion.Contratos =>
            "Cambios en bloque sobre contratos: renovaciones, agentes, administradores, " +
            "códigos y las validaciones.",
        SeccionOperacion.Productos =>
            "Asignación de productos a contratos, con su importe y su forma de aplicación.",
        SeccionOperacion.Consultas =>
            "Las consultas que se entregan en Excel. Abren contra Replica para no provocar " +
            "bloqueos a los usuarios de SIGE; puedes cambiar de entorno en cada una.",
        SeccionOperacion.Facturas =>
            "Descarga y organización de PDF de factura, y utilidades sobre los XML de facturación.",
        _ => "Mantenimiento de las tablas de apoyo y de la configuración de la aplicación."
    };

    protected override void OnClosed(EventArgs e)
    {
        _vm.PropertyChanged -= VmPropertyChanged;
        SesionActual.Cerrar();
        base.OnClosed(e);
    }

    // ============================================================
    // BUSCADOR
    // ============================================================

    private void ShellPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            AbrirBuscador();
            e.Handled = true;
        }
    }

    private void Buscar_Click(object sender, RoutedEventArgs e) => AbrirBuscador();

    private void AbrirBuscador()
    {
        _buscador.Abierto = true;
        CapaBuscador.Visibility = Visibility.Visible;

        // El foco hay que darlo cuando la capa ya es visible; si se hace antes, WPF lo
        // descarta porque el control todavía no está en el árbol visual.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            CajaBuscar.Focus();
            CajaBuscar.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void CerrarBuscador()
    {
        _buscador.Abierto = false;
        CapaBuscador.Visibility = Visibility.Collapsed;
    }

    private void CerrarBuscador_Click(object sender, MouseButtonEventArgs e) => CerrarBuscador();

    /// <summary>
    /// Las flechas y el Intro se atienden en la caja de texto, no en la lista: así se puede
    /// seguir escribiendo y moverse sin sacar las manos del teclado ni cambiar el foco.
    /// </summary>
    private void CajaBuscar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CerrarBuscador();
                e.Handled = true;
                break;

            case Key.Down:
                _buscador.Mover(1);
                DesplazarAlSeleccionado();
                e.Handled = true;
                break;

            case Key.Up:
                _buscador.Mover(-1);
                DesplazarAlSeleccionado();
                e.Handled = true;
                break;

            case Key.Enter:
                AbrirSeleccionado();
                e.Handled = true;
                break;
        }
    }

    private void DesplazarAlSeleccionado()
    {
        if (_buscador.Seleccionado is not null) ListaBuscar.ScrollIntoView(_buscador.Seleccionado);
    }

    private void ListaBuscar_Click(object sender, MouseButtonEventArgs e) => AbrirSeleccionado();

    /// <summary>
    /// Abre la operación elegida: primero lleva a su sección —así la barra lateral queda
    /// marcada y el botón «volver» tiene a dónde ir— y luego abre el formulario encima.
    /// </summary>
    private void AbrirSeleccionado()
    {
        var elegido = _buscador.Seleccionado;
        if (elegido is null) return;

        CerrarBuscador();

        var definicion = elegido.Definicion;

        var item = _vm.Navegacion.FirstOrDefault(i => i.SeccionCatalogo == definicion.Seccion);
        if (item is null) return;

        _vm.SeccionActual = item;   // esto crea o recupera la página de la sección

        if (_paginas.TryGetValue(item.Seccion, out var paginaSeccion))
        {
            AbrirOperacion(definicion, paginaSeccion);
        }
    }
}
