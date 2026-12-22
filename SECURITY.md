# Segurança do AiKit

## Como relatar uma vulnerabilidade

**Não abra issue pública.** Use o relato privado do GitHub: aba **Security** → **Report a vulnerability**.
Você recebe resposta em até 5 dias úteis. A correção sai numa versão nova, com crédito a quem relatou, se a pessoa quiser.

## Versões com correção de segurança

| Versão | Recebe correção |
| --- | --- |
| a mais recente publicada (veja [Releases](https://github.com/julioTiTE/aikit/releases)) | sim |
| anteriores | não: atualize |

## Como o kit é protegido

- **Dados pessoais (LGPD):** CPF, CNS e telefone são mascarados antes de chegar ao modelo. A auditoria registra quem, o quê e quanto tempo, **nunca** perguntas nem argumentos de ferramentas.
- **Modelo local por padrão** (Ollama): o dado não sai da rede.
- **Ferramentas só de leitura.** Ações que alteram dados (AiKit.Agents) viram **propostas**:
  - de uso único;
  - ligadas ao usuário;
  - com prazo;
  - com argumentos conferidos antes (valores ditos pelo operador, datas futuras, validação do sistema).

  Só executam com aprovação humana.
- **Acesso:** política de autorização do sistema; sem política, só localhost. MCP com chave por cliente (mínimo 24 caracteres, comparação em tempo constante). Token antifalsificação nas telas.
- **Segredos** só em variáveis de ambiente ou user-secrets, nunca no repositório.
- **Injeção de prompt** (`AiKit:Security:Documents` e `ToolResults`): documentos e resultados de consulta são dados, não ordens. O texto não consegue fechar o bloco de dados, linhas que parecem ordens são marcadas (ou removidas), e uma consulta suspeita não serve de fonte para argumentos de ação. Nenhum filtro pega tudo: a garantia é a aprovação humana.
- **Consumo ilimitado** (`AiKit:Security:TokenBudget`): cota de tokens por usuário, desligada por padrão.
- **Riscos de IA:** o desenho segue o OWASP Top 10 para aplicações LLM (injeção de prompt, agência excessiva, consumo ilimitado etc.).

## Automação de segurança no repositório

| O quê | Onde | O que faz |
| --- | --- | --- |
| CodeQL | `.github/workflows/codeql.yml` | Análise estática de C# e JavaScript em todo PR, na main e toda semana |
| Dependabot | `.github/dependabot.yml` | PR semanal com versões novas e correções de segurança (NuGet e actions) |
| Auditoria NuGet | `Directory.Build.props` + CI | Vulnerabilidade alta ou crítica em dependência quebra o build |
| Atestado de origem | `.github/workflows/release.yml` | Cada pacote publicado tem prova de que saiu deste repositório e deste workflow |
| Evals no CI | `.github/workflows/eval.yml` | Falha com o revisor abaixo de 85% (F1) ou com ferramentas, agentes ou ataques abaixo de 90% |
