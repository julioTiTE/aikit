output "fila_url" {
  description = "URL da fila de indexação (AiKit__Ingest__Sqs__QueueUrl)."
  value       = aws_sqs_queue.ingestao.id
}

output "fila_erros_url" {
  description = "URL da fila de erros."
  value       = aws_sqs_queue.erros.id
}

output "topico_alertas_arn" {
  description = "Tópico SNS dos alertas."
  value       = aws_sns_topic.alertas.arn
}

output "politicas" {
  description = "Políticas IAM para anexar aos papéis da API (publicar) e do worker (consumir)."
  value = {
    publicar = aws_iam_policy.publicar.arn
    consumir = aws_iam_policy.consumir.arn
  }
}

output "variaveis_aikit" {
  description = "Variáveis de ambiente para a API e o worker usarem esta fila."
  value = merge(
    {
      AiKit__Ingest__Sqs__QueueUrl = aws_sqs_queue.ingestao.id
      AiKit__Ingest__MaxAttempts   = tostring(var.max_tentativas)
      AWS_REGION                   = var.regiao
    },
    var.localstack ? { AiKit__Ingest__Sqs__ServiceUrl = var.localstack_url } : {}
  )
}
