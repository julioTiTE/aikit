# Filas da indexação. Diferente do RabbitMQ, o SQS não tem "ack":
#   - o worker RECEBE a mensagem, e ela fica invisível por visibilidade_segundos;
#   - deu certo: o worker APAGA a mensagem;
#   - deu errado: o worker não apaga (e encurta a invisibilidade para a espera da repetição); ela reaparece;
#   - recebida max_tentativas vezes sem ser apagada: o próprio SQS move para a fila de erros (redrive policy).
# A política de repetição mora na INFRAESTRUTURA, não no código.

# ARN da fila de indexação montado pelo nome: a fila de erros precisa dele, e a de indexação precisa do ARN da de
# erros. Usar aws_sqs_queue.ingestao.arn aqui criaria um ciclo.
data "aws_caller_identity" "atual" {}
data "aws_partition" "atual" {}

locals {
  nome_fila = "${var.prefixo}-ingestao"
  arn_fila  = "arn:${data.aws_partition.atual.partition}:sqs:${var.regiao}:${data.aws_caller_identity.atual.account_id}:${local.nome_fila}"
}

resource "aws_sqs_queue" "erros" {
  name                      = "${var.prefixo}-ingestao-erros"
  message_retention_seconds = var.dias_erros * 86400
  sqs_managed_sse_enabled   = true # cifrada em repouso (chave gerenciada pelo SQS, sem custo)

  # Só a fila de indexação pode mandar mensagens para esta fila de erros. Fica dentro da fila (e não num
  # aws_sqs_queue_redrive_allow_policy separado): no destroy a fila é apagada direto, sem "limpar" o atributo antes.
  redrive_allow_policy = jsonencode({
    redrivePermission = "byQueue"
    sourceQueueArns   = [local.arn_fila]
  })
}

resource "aws_sqs_queue" "ingestao" {
  name                       = local.nome_fila
  visibility_timeout_seconds = var.visibilidade_segundos
  message_retention_seconds  = 4 * 86400 # pedido parado há 4 dias já não interessa
  receive_wait_time_seconds  = 20        # long polling: menos chamadas vazias (e menos custo)
  sqs_managed_sse_enabled    = true

  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.erros.arn
    maxReceiveCount     = var.max_tentativas
  })
}
