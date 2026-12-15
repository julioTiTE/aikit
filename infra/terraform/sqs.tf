# Filas da indexação. Diferente do RabbitMQ, o SQS não tem "ack":
#   - o worker RECEBE a mensagem, e ela fica invisível por visibilidade_segundos;
#   - deu certo: o worker APAGA a mensagem;
#   - deu errado: o worker não apaga (e encurta a invisibilidade para a espera da repetição); ela reaparece;
#   - recebida max_tentativas vezes sem ser apagada: o próprio SQS move para a fila de erros (redrive policy).
# A política de repetição mora na INFRAESTRUTURA, não no código.

resource "aws_sqs_queue" "erros" {
  name                      = "${var.prefixo}-ingestao-erros"
  message_retention_seconds = var.dias_erros * 86400
  sqs_managed_sse_enabled   = true # cifrada em repouso (chave gerenciada pelo SQS, sem custo)
}

resource "aws_sqs_queue" "ingestao" {
  name                       = "${var.prefixo}-ingestao"
  visibility_timeout_seconds = var.visibilidade_segundos
  message_retention_seconds  = 4 * 86400 # pedido parado há 4 dias já não interessa
  receive_wait_time_seconds  = 20        # long polling: menos chamadas vazias (e menos custo)
  sqs_managed_sse_enabled    = true

  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.erros.arn
    maxReceiveCount     = var.max_tentativas
  })
}

# Só a fila de indexação pode mandar mensagens para esta fila de erros
resource "aws_sqs_queue_redrive_allow_policy" "erros" {
  queue_url = aws_sqs_queue.erros.id

  redrive_allow_policy = jsonencode({
    redrivePermission = "byQueue"
    sourceQueueArns   = [aws_sqs_queue.ingestao.arn]
  })
}
