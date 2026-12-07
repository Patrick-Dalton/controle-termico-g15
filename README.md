# Controle Térmico G15

<p align="center"><img src="assets/logo.png" width="128" alt="Logo"></p>

Este programa controla as ventoinhas e monitora a temperatura do **Dell G15 5520**. É feito para quem ficou sem o Alienware Command Center (AWCC) ou não quer usá-lo.

O **modo inteligente** acompanha a temperatura da CPU e da GPU. Ele aumenta as ventoinhas antes do calor chegar e só as diminui quando a temperatura realmente se estabiliza. Tudo isso com travas de segurança para nada esquentar demais.

<p align="center"><img src="docs/img/app.png" width="480" alt="Janela principal"></p>

## Download

Baixe o instalador na página de **[Releases](https://github.com/Patrick-Dalton/controle-termico-g15/releases/latest)** (`ControleTermicoG15-Setup-x.y.z.exe`), execute e siga os passos.

Para saber o que cada parte faz, há um manual completo em PDF em [`docs/`](docs/), e ele também é instalado junto com o programa.

> Requisitos: Windows 10 ou 11 de 64 bits, Dell G15 5520 (outros G15 podem funcionar) e o driver Dell/Alienware de WMI que já vem no notebook. O programa pede permissão de administrador, porque o controle das ventoinhas exige isso.

## Recursos

- **Modo inteligente** com três perfis (Silencioso, Equilibrado e Desempenho). Ele prevê a temperatura pela tendência dos últimos segundos, sobe rápido e desce devagar.
- **Modo manual**: você escolhe a porcentagem do reforço.
- **Modos da BIOS**: Equilibrado e G-Mode (ventoinhas no máximo).
- Monitoramento de CPU, GPU (também pela NVIDIA) e RPM de cada ventoinha, com gráfico.
- **Widget** flutuante ou em overlay sobre jogos, compacto ou expandido, com transparência ajustável.
- Ícone perto do relógio, início com o Windows sem aviso do UAC e tutorial na primeira vez que abre.

<p align="center">
  <img src="docs/img/widget.png" height="70" alt="Widget compacto">
  <img src="docs/img/widget-expandido.png" height="140" alt="Widget expandido">
</p>

### Atalhos

| Atalho | Ação |
|---|---|
| `Ctrl+Alt+W` | Mostrar ou ocultar o widget flutuante |
| `Ctrl+Alt+O` | Mostrar ou ocultar o widget em overlay (sobre jogos, sem pegar cliques) |
| `Ctrl+Alt+P` | Abrir o painel principal |

## Segurança

- A **93 °C ou mais**, as ventoinhas vão a 100% em qualquer modo (inclusive no manual). Isso só é liberado quando a temperatura cai para 83 °C.
- Se o programa não conseguir ler os sensores 3 vezes seguidas, o controle volta para a BIOS (modo Equilibrado).
- O controle também volta para a BIOS quando o programa fecha, trava ou o Windows encerra a sessão.
- A desinstalação remove a inicialização automática e as configurações.

## Compilar o código

Não é preciso instalar Visual Studio, porque o compilador C# já vem no Windows:

```powershell
.\build.ps1            # gera dist\G15Fan.exe e o instalador (se o Inno Setup 6 estiver instalado)
.\build.ps1 -SemSetup  # só o programa
```

O código fica em [`src/G15Fan.cs`](src/G15Fan.cs) e o instalador em [`installer/G15Fan.iss`](installer/G15Fan.iss).

## Aviso

Este é um projeto independente, **sem vínculo com a Dell Inc. ou a Alienware**. Ele foi testado no Dell G15 5520 e você o usa **por sua conta e risco**. Licença [MIT](LICENSE).

---

Desenvolvido por **Patrick Dalton de França**.
