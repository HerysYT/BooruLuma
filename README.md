# BooruLuma

**BooruLuma** (formerly BooruChan) is a free, open-source booru viewer for Windows and Android. Browse images, GIFs, videos and albums from compatible booru sites.

[Download for Windows or Android](https://github.com/HerysYT/BooruLuma/releases/latest) | [Download on itch.io](https://herys.itch.io/booruchan)

<img src="KinoshitaProductions.BooruNav/Assets/BooruChan.png" width="96" alt="Ícone do BooruLuma">

Cliente de galerias booru para Windows e Android, com busca por tags, favoritos locais, importação/exportação e suporte a DAPI, Danbooru, e621/e926, Moebooru e fontes de álbuns.

Fork de [KinoshitaProductions.BooruNav.NET](https://github.com/KinoshitaProductions/KinoshitaProductions.BooruNav.NET), baseado no commit `d1f281f` da branch `0-initial-work`.

## Instalação e uso

- **Windows x64**. Extraia o pacote inteiro e abra `BooruLuma.exe`. O runtime e o player VLC acompanham o pacote.
- **Android 12 ou mais recente**. Instale o APK. O pacote de teste usa assinatura de desenvolvimento. Vídeos tocam dentro do app. A opção de abrir a imagem original usa o navegador.

A galeria abre no Safebooru na primeira execução. O seletor mantém as tags da busca ao trocar de booru. Use o **X** no campo para limpar as tags. No Windows, use **Ctrl+Z** para desfazer. Role até perto do fim da galeria para carregar mais posts automaticamente. Use sublinhado dentro de tags compostas, como `round_glasses`, e separe tags diferentes com espaços. Para pesquisar vários nomes ou consultas ao mesmo tempo (por exemplo, um artista com dois nomes), separe as partes com `,` ou ` | ` (como `cham22, chamchami` ou `cham22 | chamchami`): os resultados aparecem juntos sem duplicatas, e as sugestões completam apenas a parte onde o cursor está. Ao reabrir o app, a galeria volta à última busca e posição. Role para cima para recuperar os resultados anteriores.

### Sites compatíveis

O menu **+ → Fontes compatíveis** oferece atalhos para as fontes opcionais. Você também pode digitar o domínio de outros sites com API DAPI ou Danbooru compatível.

| Site | Endereço | Acesso |
| --- | --- | --- |
| Safebooru | `safebooru.org` | Fonte inicial, consulta pública |
| Gelbooru | `gelbooru.com` | Adicione o ID e a chave nas configurações se a API pedir credenciais |
| Danbooru | `danbooru.donmai.us` | Consulta pública, com credenciais opcionais |
| e621 | `e621.net` | Consulta pública, usuário e chave opcionais. Exibe somente Geral no cadastro inicial |
| e926 | `e926.net` | Fonte com classificação Geral |
| Rule34.xxx | `rule34.xxx` | Exige ID e chave da API. Aceita o trecho completo com os dois valores |
| Yande.re | `yande.re` | Consulta pública. Exibe somente Geral no cadastro inicial |
| Konachan | `konachan.net` e `konachan.com` | Consulta pública. A edição .net serve conteúdo classificado como Geral e a .com começa com o filtro Geral |
| Nozomi, Hitomi e nhentai | `nozomi.la`, `hitomi.la`, `nhentai.net` | Opcionais. Veja abaixo |

Em **Filtros → Proporção**, marque **Quadrada (1:1)**, **Vertical** e **Horizontal** nas combinações desejadas. Vertical inclui qualquer imagem mais alta que larga e horizontal inclui qualquer imagem mais larga que alta. Com todas marcadas, também aparecem mídias sem dimensões informadas. Os ícones de vídeo e GIF identificam as mídias na galeria.

Em **Filtros → Ordem**, marque **Mais populares primeiro** para ordenar a busca pela popularidade do site. No Pixiv, que só ordena para contas pagas, a opção se chama **Só obras populares** e mostra as obras com marca de popularidade, sem precisar de login. Ela não muda a página de um artista. Nas tags maiores do Danbooru, a ordem vale para o último mês.

### Fontes de álbuns e Nozomi

O Nozomi é opcional. Para ativá-lo, informe `nozomi.la` em **Adicionar booru** e salve. Esse site pode exibir conteúdo adulto e não oferece filtro de classificação no app.

Para adicionar o Hitomi, informe `hitomi.la` em **Adicionar booru** e salve. A galeria mostra uma capa por álbum. Abra a capa e use as setas de mídia para passar pelas páginas. A busca aceita termos, filtros como `language:english` e `type:anime` (vídeos) e links de álbuns do Hitomi. O idioma e o tipo também aparecem nas tags do álbum e nas sugestões. A fonte é opcional, pode exibir conteúdo adulto e não oferece filtro de classificação no app.

Para usar o nhentai, adicione `nhentai.net`. A grade mostra as capas e as páginas só são consultadas quando você abre um álbum. A busca aceita os termos da API, IDs e links de álbum. Se você tiver uma chave da API v2, pode guardá-la em **Credenciais da API**. A fonte é opcional, exibe conteúdo adulto e não oferece filtro de classificação no app.

Na prévia, abra **Tags** pelo ícone no canto superior direito. Cada toque alterna entre incluir a tag na busca (**+**), bloqueá-la no booru do post (**−**) e deixá-la neutra (**○**). Marque quantas quiser e use o botão de confirmação ou volte para aplicar as mudanças e atualizar a galeria. As cores indicam o tipo de tag. Artistas aparecem primeiro, seguidos pelos metadados. As demais tags ficam em ordem alfabética.

Ao incluir uma tag, o app mostra em **Combina com** outras tags que costumam aparecer com ela. Toque nas que quiser somar à busca. Hitomi e nhentai não têm essa lista.

No Android, deslize sobre a imagem para passar entre as mídias e os posts. Os botões de seta também navegam pelos posts.

Em telas estreitas no Android, **Explorar** e **Favoritos** ficam na barra inferior. No topo, escolha o booru, busque por tags e abra **Filtros** para ajustar a classificação. **Opções** reúne cadastro de boorus, buscas salvas e downloads em lote. Para baixar vários posts, toque em **Opções → Selecionar posts** e use **Baixar** na barra inferior.

Abra um post para reproduzir o GIF no Windows ou no Android. As miniaturas da galeria ficam estáticas. Os downloads individuais e em lote preservam o formato e a resolução do arquivo original disponibilizado pelo site. Se o original estiver indisponível, o app informa a falha.

No Pixiv, as animações (ugoira) tocam no app e são salvas como WebP animado. A busca aceita tags no formato dos boorus, como `hatsune_miku twintails`: o app procura também os nomes usados no Pixiv, em japonês. Sem login, o Pixiv entrega até 10 páginas por busca e nenhum conteúdo R-18. Ao abrir uma obra, a prévia aparece de imediato e imagens, animações, vídeos e álbuns continuam tentando reconectar automaticamente em conexões lentas ou instáveis.

O visualizador ocupa a área do app. Em telas estreitas, as setas dos posts, **Baixar** e **Favoritar** ficam abaixo da mídia. **Tags** e **Mais** ficam no topo. Toque no ícone de áudio para alternar o mudo e use o slider ao lado para ajustar o volume, que é salvo no perfil. Vídeos começam automaticamente e no mudo. Abra **Mais → Iniciar vídeos no mudo** para mudar essa preferência.

As imagens abrem na versão leve do site, e as dos posts vizinhos são baixadas antes. **Ver original** carrega o arquivo completo na mesma tela. Use dois dedos, dois toques rápidos ou a roda do mouse para dar zoom. Nos vídeos, o botão aparece quando o site oferece uma cópia menor.

No Android, vídeos maiores que 1080p usam uma versão menor oferecida pelo site ou uma cópia temporária preparada no aparelho. A preparação exibe progresso e o tempo depende do tamanho do vídeo e do celular. Se a conversão falhar, o app tenta reproduzir o original. Baixar continua salvando o arquivo original.

Use **Adicionar booru** e informe o domínio, como `exemplo.org`. O app acrescenta HTTPS, detecta DAPI ou Danbooru e usa o domínio como nome se o campo estiver vazio. Sites com API pública funcionam com as credenciais em branco. Quando o site exigir autenticação, abra **Configurar** para informar seu usuário ou ID e sua chave. Se a detecção falhar, o tipo de API pode ser escolhido manualmente.

No Android, toque em **Salvar** para guardar as credenciais no aparelho. As chaves da API ficam cifradas com o Android Keystore.

Use **Classificação** para marcar as categorias visíveis e **Configurar** para editar o perfil do site. Em **Favoritos**, use **Exportar** e **Importar** para transferir a coleção em JSON.

Abra **Tags bloqueadas** no menu da galeria e escolha **Todos os boorus** ou o site atual. Digite `-bara` para ocultar posts com essa tag ou `+landscape` para mostrar apenas posts com essa tag. Separe várias entradas por espaços. Clique em uma tag da lista para alternar entre **Negativo**, **Positivo** e **Desativado**. Cada regra do site prevalece sobre a regra global da mesma tag. O filtro vale na galeria, nos favoritos exibidos e nos downloads. Para excluir uma tag de uma única busca, digite `-bara` no campo de busca.

Use o botão de marcador ao lado de **Buscar** para abrir a **Biblioteca de buscas**. Salve uma tag ou uma consulta com várias tags no booru atual. Em **Buscas recentes**, você pode ativar e limpar o histórico de buscas. Em **Baixados**, navegue offline em grade pelas mídias salvas na sua pasta de downloads (imagens com zoom, GIFs e WebPs animados, vídeos no player do app e álbuns por páginas), sem precisar de internet.

Para baixar vários posts, segure uma miniatura ou abra **Selecionar posts** pelo ícone de caixa marcada. Marque os posts e toque em **Baixar** para adicioná-los à fila. Use o **X** para sair da seleção. Os arquivos do app que já estão na pasta escolhida aparecem como **Já baixado** e são pulados.

No menu **Download em lote**, use **Baixar tudo das tags**. Digite uma ou mais tags, como `landscape round_glasses`, e escolha uma pasta. O app percorre as páginas disponíveis no booru selecionado com os filtros ativos e salva as mídias originais. Repita o lote na mesma pasta para pular os arquivos já salvos.

No Android, **Baixar** abre o seletor do sistema na primeira vez. Escolha ou crie uma subpasta e toque em **Usar esta pasta**. O app lembra o destino para downloads individuais e em lote. Para trocar, use **Pasta de downloads** no menu de opções da prévia ou no menu de lote. **Salvar como…** permite escolher o nome e o local de um arquivo.

Quedas de conexão e respostas temporárias do servidor são tentadas novamente. No Android, downloads iniciados no app continuam com outra tela aberta ou com a tela bloqueada. Autorize notificações para acompanhar e cancelar a transferência pela área de notificações. Se o sistema encerrar o app, você pode repetir o lote na mesma pasta.

No Windows, **Ctrl+S** baixa a mídia, **Ctrl+Shift+S** abre Salvar como e **Ctrl+D** alterna o favorito. **Alt+←/→** navega pela prévia. O perfil é guardado em `%LOCALAPPDATA%\BooruNav`.

## Compilar e verificar

Instale o SDK .NET 10. Execute os comandos a partir da raiz do repositório. Os projetos de teste e o Desktop podem ser compilados individualmente.

```powershell
dotnet build KinoshitaProductions.BooruNav.UnitTests -c Release
dotnet KinoshitaProductions.BooruNav.UnitTests/bin/Release/net10.0/KinoshitaProductions.BooruNav.UnitTests.dll -noColor
dotnet build KinoshitaProductions.BooruNav.UiTests -c Release
dotnet KinoshitaProductions.BooruNav.UiTests/bin/Release/net10.0/KinoshitaProductions.BooruNav.UiTests.dll -noColor
dotnet publish KinoshitaProductions.BooruNav.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```

O workflow **CI** executa testes e gera um artefato Windows x64. **Android development APK** pode ser acionado manualmente em Actions e gera um APK instalável com assinatura de teste.

## Android e iOS

O projeto Android usa `net10.0-android` e o identificador `io.github.herysyt.booruchan`. Instale o workload Android do .NET 10, um JDK compatível e o Android SDK exigido por esse workload.

```powershell
dotnet workload install android
dotnet build KinoshitaProductions.BooruNav.Android -c Release "-t:Rebuild;SignAndroidPackage" -p:AndroidPackageFormats=apk -p:AndroidKeyStore=false -p:RunAOTCompilation=false -p:PublishTrimmed=false -p:EmbedAssembliesIntoApk=true
```

O APK de desenvolvimento usa uma assinatura de teste. Para distribuir atualizações públicas, use uma chave de assinatura própria e estável com o comando de publicação. Configure os parâmetros de assinatura fora do repositório. A documentação oficial descreve os requisitos e as propriedades de assinatura. [Compilação Android](https://learn.microsoft.com/dotnet/android/building-apps/build-process)

O projeto iOS precisa de um Mac, Xcode, workload iOS e configuração de assinatura Apple para gerar um app instalável.

## Créditos

- **Base do projeto** – Kinoshita Productions e colaboradores do BooruNav.NET. [Repositório original](https://github.com/KinoshitaProductions/KinoshitaProductions.BooruNav.NET)
- **Referência de uso e desempenho** – khoadng e colaboradores do Boorusama. Consultamos o fluxo de prévias, os downloads em lote, as tags favoritas e o bloqueio de tags global e por perfil. [Boorusama](https://github.com/khoadng/Boorusama)
- **Referência de configurações** – nullxception e colaboradores do BooruSphere. Consultamos o bloqueio de tags, o backup e a restauração. [BooruSphere](https://github.com/nullxception/boorusphere)
- **Outras referências consultadas** – Bionus e colaboradores do Grabber, pelo fluxo de downloads e pelos nomes de arquivo, e weekanya e colaboradores do Booru, pelos modos de qualidade de imagem e pelo uso de dados no celular. [Grabber](https://github.com/Bionus/imgbrd-grabber) · [Booru](https://github.com/weekanya/Booru)

Os ícones do seletor vêm dos próprios sites. [Safebooru](https://safebooru.org/favicon.ico) · [Gelbooru](https://gelbooru.com/favicon.ico) · [Nozomi.la](https://j.gold-usergeneratedcontent.net/favicon-32x32.png)

## Licença e distribuição

O código é distribuído sob a GNU Affero General Public License versão 3, conforme [LICENSE](LICENSE). Preserve os avisos de autoria, a licença e disponibilize o código correspondente ao distribuir alterações. Os avisos das bibliotecas de vídeo ficam em [Licenses](KinoshitaProductions.BooruNav.Desktop/Licenses).

Para preparar uma Release, execute o CI e a compilação Android na mesma revisão do código. Anexe o ZIP Windows e o APK aos arquivos da Release. Identifique o APK como versão de teste enquanto usar a assinatura de desenvolvimento. Guarde a chave de publicação, credenciais de boorus e favoritos fora do repositório.
